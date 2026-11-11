using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using EEPK_Organiser.Forms;
using IggyEditor.Model;
using IggyEditor.ViewModel;
using LB_Common.Forms;
using LB_Common.Mvvm;
using MahApps.Metro.IconPacks;
using Xv2CoreLib.Color;
using Xv2CoreLib.Iggy;

namespace IggyEditor.View
{
    /// <summary>
    /// The timeline panel: playback, the breadcrumb of open timelines, the drawn dope sheet (TimelineSurface), markers, and
    /// the keyframe, color and frame range tools. Every change goes through Edits, so it has an undo step.
    /// </summary>
    public partial class TimelineView : AutoObservableUserControl
    {
        //Copied keyframes stay for the session, so they can be pasted into another timeline or movie
        private static KeyframeClip clipboard;

        private readonly DispatcherTimer playTimer = new DispatcherTimer();
        private IggyDocument document;
        private int ownerId;
        private List<IggyTimelineCommand> commands;
        private List<string> crumbs = new List<string>();
        private string hoverText;

        public event Action<int> FrameChanged;
        public event Action<int> RowSelected;
        //The place that created the object on a double-clicked row
        public event Action<IggyPlace> SpriteOpened;
        public event Action<int> CrumbClicked;

        //The object the canvas and property panel show, for the color tools
        public DisplayObject SelectedObject { get; set; }

        public List<string> Crumbs
        {
            get => crumbs;
            set
            {
                crumbs = value;
                NotifyPropertyChanged(nameof(Crumbs));
            }
        }

        //What the mouse is over in the surface: a keyframe or a marker
        public string HoverText
        {
            get => hoverText;
            set
            {
                if (value == hoverText)
                    return;

                hoverText = value;
                NotifyPropertyChanged(nameof(HoverText));
            }
        }

        public int Frame
        {
            get => surface.Frame;
            set
            {
                surface.Frame = value;
                surface.ShowFrame(value);
                surface.InvalidateVisual();
                NotifyPropertyChanged(nameof(FrameText));
            }
        }

        public int? SelectedDepth
        {
            get => surface.SelectedDepth;
            set
            {
                surface.SelectedDepth = value;
                surface.InvalidateVisual();
            }
        }

        public int FrameCount => surface.FrameCount;
        public bool HasTimeline => commands != null;
        public bool HasFrames => surface.FrameCount > 1;
        public bool Loop { get; set; } = true;
        public PackIconMaterialKind PlayIcon => playTimer.IsEnabled ? PackIconMaterialKind.Pause : PackIconMaterialKind.Play;

        public string FrameText
        {
            get
            {
                if (commands == null)
                    return "No timeline";

                string label = surface.Markers.Where(marker => marker.Frame == surface.Frame).Select(marker => marker.Label.Name).FirstOrDefault();
                return $"Frame {surface.Frame + 1} / {surface.FrameCount}{(label != null ? $"  ({label})" : "")}";
            }
        }

        public int ScopeIndex
        {
            get => (int)Edits.Spread.Scope;
            set
            {
                Edits.Spread.Scope = (KeyframeScope)value;
                NotifyPropertyChanged(nameof(CanPickMode));
            }
        }

        public bool CanPickMode => Edits.Spread.Scope != KeyframeScope.ThisKeyframe;

        public int ModeIndex
        {
            get => Edits.Spread.Absolute ? 1 : 0;
            set => Edits.Spread.Absolute = value == 1;
        }

        //One-based for the panel
        public double? RangeStart { get; set; } = 1;
        public double? RangeEnd { get; set; } = 1;
        public double? RangeLength { get; set; } = 1;

        public TimelineView()
        {
            InitializeComponent();
            root.DataContext = this;
            surface.View = this;
            playTimer.Tick += (sender, e) => Step(1, true);
        }

        /// <summary>Show a timeline. commands is null when the selection has no timeline.</summary>
        public void Show(IggyDocument document, int ownerId, List<IggyTimelineCommand> commands, int frame)
        {
            bool otherTimeline = document != this.document || ownerId != this.ownerId || (commands == null) != (this.commands == null);
            this.document = document;
            this.ownerId = ownerId;
            this.commands = commands;
            playTimer.Interval = TimeSpan.FromSeconds(1 / Math.Max(1f, document?.FrameRate ?? 30));
            surface.Load(document, commands, frame);
            surface.ShowFrame(frame);

            //A newly shown timeline starts with all its frames in view
            if (otherTimeline)
                surface.FitFrames();

            NotifyPropertyChanged(nameof(HasTimeline));
            NotifyPropertyChanged(nameof(HasFrames));
            NotifyPropertyChanged(nameof(FrameCount));
            NotifyPropertyChanged(nameof(FrameText));
        }

        #region Playback
        public void StopPlaying()
        {
            playTimer.Stop();
            NotifyPropertyChanged(nameof(PlayIcon));
        }

        private void Play_Click(object sender, RoutedEventArgs e) => TogglePlay();

        private void TogglePlay()
        {
            if (playTimer.IsEnabled)
            {
                StopPlaying();
                return;
            }

            if (!HasFrames)
                return;

            if (!Loop && surface.Frame == surface.FrameCount - 1)
                Scrub(0);

            playTimer.Start();
            NotifyPropertyChanged(nameof(PlayIcon));
        }

        private void Step(int delta, bool playing = false)
        {
            if (surface.FrameCount == 0)
                return;

            int next = surface.Frame + delta;

            if (playing && !Loop && next >= surface.FrameCount)
            {
                StopPlaying();
                return;
            }

            Scrub((next + surface.FrameCount) % surface.FrameCount);
        }

        public void Scrub(int frame)
        {
            if (frame == surface.Frame || frame < 0 || frame >= surface.FrameCount)
                return;

            Frame = frame;
            FrameChanged?.Invoke(frame);
        }

        private void FirstFrame_Click(object sender, RoutedEventArgs e) => Scrub(0);

        private void PreviousFrame_Click(object sender, RoutedEventArgs e) => Step(-1);

        private void NextFrame_Click(object sender, RoutedEventArgs e) => Step(1);

        private void LastFrame_Click(object sender, RoutedEventArgs e) => Scrub(surface.FrameCount - 1);

        private void Fit_Click(object sender, RoutedEventArgs e) => surface.FitFrames();
        #endregion

        #region Called by the surface
        public void SelectRow(TimelineRow row, bool open)
        {
            //A row shows the object alive on the current frame, else the closest one, so the playhead moves to it
            IggyPlace GetShownPlace() => row.Spans.Where(span => span.Start <= surface.Frame && surface.Frame < span.End).Select(span => span.Place).FirstOrDefault();

            if (GetShownPlace() == null && row.Spans.Count > 0)
                Scrub(row.Spans.OrderBy(span => Math.Min(Math.Abs(span.Start - surface.Frame), Math.Abs(span.End - 1 - surface.Frame))).First().Start);

            RowSelected?.Invoke(row.Depth);

            if (open)
            {
                IggyPlace place = GetShownPlace() ?? row.FirstPlace;

                if (place != null)
                    SpriteOpened?.Invoke(place);
            }
        }

        public void SelectKey(int frame, TimelineRow row)
        {
            Scrub(frame);

            if (row != null)
                RowSelected?.Invoke(row.Depth);
        }

        public void MoveSelectedKeys(int delta)
        {
            var keys = surface.GetSelectedKeys().ToList();
            int first = keys.Min(key => key.Frame), last = keys.Max(key => key.Frame);
            delta = Math.Max(-first, Math.Min(surface.FrameCount - 1 - last, delta));
            Run("Move keyframes", () => Edits.MoveKeyframes(document, ownerId, keys.Select(key => key.Command), delta));
        }

        public void AddMarker(int frame)
        {
            string name = StringInput.Show("Add marker", "Name", GetFreeMarkerName(), null, "AS3 uses the marker name as the frame label in gotoAndPlay and gotoAndStop.");

            if (name != null)
                Run("Add marker", () => surface.SelectedMarker = Edits.AddLabel(document, ownerId, frame, name));
        }

        public void RenameMarker(IggyFrameLabel label)
        {
            string name = StringInput.Show("Rename marker", "Name", label.Name, null, "Change the AS3 code that uses the old name too.");

            if (name != null && name != label.Name)
                Run("Rename marker", () => Edits.RenameLabel(document, ownerId, label, name));
        }

        public void MoveMarker(IggyFrameLabel label, int frame) => Run("Move marker", () => Edits.MoveLabel(document, ownerId, label, frame));

        private string GetFreeMarkerName()
        {
            var used = new HashSet<string>(surface.Markers.Select(marker => marker.Label.Name));
            int number = surface.Frame + 1;
            string name = $"F_{number}";

            for (int i = 2; used.Contains(name); i++)
                name = $"F_{number}_{i}";

            return name;
        }
        #endregion

        private void Run(string title, Action edit)
        {
            if (document != null && commands != null)
                PropertyViewModel.RunEdit(title, edit);
        }

        private void Crumb_Click(object sender, RoutedEventArgs e)
        {
            int index = crumbs.IndexOf((string)((FrameworkElement)sender).DataContext);

            if (index >= 0 && index < crumbs.Count - 1)
                CrumbClicked?.Invoke(index);
        }

        #region Keyframes
        public void HandleKey(KeyEventArgs e)
        {
            bool control = (Keyboard.Modifiers & ModifierKeys.Control) != 0;

            switch (e.Key)
            {
                case Key.Delete when surface.Selected.Count > 0:
                    DeleteKeys_Click(this, e);
                    break;
                case Key.Delete when surface.SelectedMarker != null:
                    DeleteMarker_Click(this, e);
                    break;
                case Key.C when control:
                    Copy_Click(this, e);
                    break;
                case Key.V when control:
                    Paste_Click(this, e);
                    break;
                case Key.A when control:
                    SelectAll_Click(this, e);
                    break;
                case Key.M when !control:
                    AddMarker_Click(this, e);
                    break;
                case Key.Space:
                    TogglePlay();
                    break;
                case Key.Left:
                    Step(-1);
                    break;
                case Key.Right:
                    Step(1);
                    break;
                case Key.Home:
                    Scrub(0);
                    break;
                case Key.End:
                    Scrub(surface.FrameCount - 1);
                    break;
                default:
                    return;
            }

            e.Handled = true;
        }

        private void Copy_Click(object sender, RoutedEventArgs e)
        {
            if (surface.Selected.Count > 0)
                Run("Copy keyframes", () => clipboard = Edits.CopyKeyframes(document, ownerId, surface.Selected));
        }

        private void Paste_Click(object sender, RoutedEventArgs e)
        {
            if (clipboard == null || clipboard.Keyframes.Count == 0)
                return;

            //Keyframes of one row go onto the selected row, as Blender pastes onto the selected channel
            bool oneRow = clipboard.Keyframes.Select(key => key.Place.Depth).Distinct().Count() == 1;
            int? depth = oneRow ? SelectedDepth : null;
            Run("Paste keyframes", () => ReportSkipped(Edits.PasteKeyframes(document, ownerId, clipboard, surface.Frame, depth), "Paste keyframes"));
        }

        private static void ReportSkipped(int skipped, string title)
        {
            if (skipped > 0)
                MessagePrompt.Show($"{skipped} keyframes were not pasted: their row has no object on that frame, or the frame is after the last frame.", title,
                    MessagePromptButtons.OK, MessagePromptIcon.Information);
        }

        private void DeleteKeys_Click(object sender, RoutedEventArgs e)
        {
            if (surface.Selected.Count > 0)
                Run("Delete keyframes", () => Edits.DeleteKeyframes(document, ownerId, surface.Selected.ToList()));
        }

        private void SelectAll_Click(object sender, RoutedEventArgs e)
        {
            surface.Selected.UnionWith(surface.Rows.SelectMany(row => row.Keys).Select(key => key.Command));
            surface.InvalidateVisual();
        }

        public void InsertFrame() => Run("Insert frame", () => Edits.InsertFrames(document, ownerId, surface.Frame, 1));

        public void RemoveFrame() => Run("Remove frame", () => Edits.RemoveFrames(document, ownerId, surface.Frame, 1));

        private void InsertFrame_Click(object sender, RoutedEventArgs e) => InsertFrame();

        private void RemoveFrame_Click(object sender, RoutedEventArgs e) => RemoveFrame();
        #endregion

        #region Markers
        private Point contextPoint;

        private void ContextMenu_Opened(object sender, RoutedEventArgs e)
        {
            contextPoint = Mouse.GetPosition(surface);
            renameMarkerItem.IsEnabled = deleteMarkerItem.IsEnabled = surface.SelectedMarker != null;
        }

        private void AddMarker_Click(object sender, RoutedEventArgs e) => AddMarker(surface.Frame);

        private void AddMarkerHere_Click(object sender, RoutedEventArgs e) => AddMarker(surface.FrameAt(contextPoint));

        private void RenameMarker_Click(object sender, RoutedEventArgs e)
        {
            if (surface.SelectedMarker != null)
                RenameMarker(surface.SelectedMarker);
        }

        private void DeleteMarker_Click(object sender, RoutedEventArgs e)
        {
            if (surface.SelectedMarker != null)
                Run("Delete marker", () => Edits.RemoveLabel(document, ownerId, surface.SelectedMarker));
        }
        #endregion

        #region Color tools
        private void HueAdjustment_Click(object sender, RoutedEventArgs e) => OpenRecolor((string)((FrameworkElement)sender).Tag, false);

        private void HueSet_Click(object sender, RoutedEventArgs e) => OpenRecolor((string)((FrameworkElement)sender).Tag, true);

        private void OpenColorMenu_Click(object sender, RoutedEventArgs e)
        {
            var menu = (ContextMenu)Resources["ColorMenu"];
            menu.PlacementTarget = colorButton;
            menu.Placement = PlacementMode.Bottom;
            menu.IsOpen = true;
        }

        //The EEPK Organiser window, linked into this project as XenoKit links it
        private void OpenRecolor(string target, bool hueSet)
        {
            const string title = "Color tools";
            IHueAdjustment colors = null;
            string name = null;

            if (target != "Selected" && SelectedObject == null)
            {
                MessagePrompt.Show("Select an object on the canvas or a row in the timeline first.", title, MessagePromptButtons.OK, MessagePromptIcon.Information);
                return;
            }

            Run(title, () =>
            {
                IList<IggyPlace> keyframes = null;

                switch (target)
                {
                    case "Keyframe":
                        keyframes = new[] { SelectedObject.LastPlace };
                        break;
                    case "Selected":
                        keyframes = surface.Selected.OfType<IggyPlace>().ToList();
                        break;
                    case "Object":
                        keyframes = Edits.GetObjectKeyframes(document, ownerId, SelectedObject.Place);
                        break;
                    case "Shape":
                        if (!(SelectedObject.CharacterId is int id) || !(SelectedObject.Document?.GetRecord(id) is IggyShape shape))
                            throw new InvalidOperationException("The selected object is not a shape.");

                        colors = Edits.GetShapeColors(document, shape);
                        name = $"Shape {id}";
                        return;
                }

                colors = Edits.GetKeyframeColors(document, ownerId, keyframes);
                name = keyframes.Count == 1 ? "Keyframe" : $"{keyframes.Count} keyframes";
            });

            if (colors == null)
                return;

            var window = new RecolorAll(colors, hueSet, name) { Owner = Window.GetWindow(this) };

            if (window.Initialize())
                window.ShowDialog();
        }
        #endregion

        private void NewStateClip_Click(object sender, RoutedEventArgs e)
        {
            if (document == null || commands == null)
                return;

            var position = document.GetNewPosition(ownerId);
            new StateClipWindow(document, ownerId, surface.Frame, position.X, position.Y) { Owner = Window.GetWindow(this) }.ShowDialog();
        }

        #region Frame range tools
        private (int First, int Last) GetRange()
        {
            int first = (int)(RangeStart ?? 1) - 1, last = (int)(RangeEnd ?? 1) - 1;
            return (Math.Max(0, Math.Min(first, last)), Math.Min(surface.FrameCount - 1, Math.Max(first, last)));
        }

        private void OpenAnimationTools_Click(object sender, RoutedEventArgs e) => OpenAnimationTools(false);

        private void OpenExtend_Click(object sender, RoutedEventArgs e) => OpenAnimationTools(true);

        //The range starts as the selected keyframes, else the whole timeline
        private void OpenAnimationTools(bool extend)
        {
            var keys = surface.GetSelectedKeys().ToList();
            int first = keys.Count > 0 ? keys.Min(key => key.Frame) : 0, last = keys.Count > 0 ? keys.Max(key => key.Frame) : surface.FrameCount - 1;
            RangeStart = first + 1;
            RangeEnd = last + 1;
            RangeLength = extend ? surface.FrameCount : last - first + 1;
            NotifyPropertyChanged(nameof(RangeStart));
            NotifyPropertyChanged(nameof(RangeEnd));
            NotifyPropertyChanged(nameof(RangeLength));
            animationToggle.IsChecked = true;
        }

        private void Extend_Click(object sender, RoutedEventArgs e) => Run("Extend animation", () => Edits.ExtendAnimation(document, ownerId, (int)(RangeLength ?? 1)));

        private void Rescale_Click(object sender, RoutedEventArgs e)
        {
            var range = GetRange();
            Run("Rescale animation", () => Edits.RescaleAnimation(document, ownerId, range.First, range.Last, (int)(RangeLength ?? 1)));
        }

        private void Reverse_Click(object sender, RoutedEventArgs e)
        {
            var range = GetRange();
            Run("Reverse animation", () => Edits.ReverseAnimation(document, ownerId, range.First, range.Last));
        }

        private void RemoveRange_Click(object sender, RoutedEventArgs e)
        {
            var range = GetRange();
            Run("Remove keyframe range", () => Edits.RemoveFrames(document, ownerId, range.First, range.Last - range.First + 1));
        }

        private void CopyRange_Click(object sender, RoutedEventArgs e)
        {
            var range = GetRange();
            Run("Copy keyframe range", () => clipboard = Edits.CopyKeyframeRange(document, ownerId, range.First, range.Last));
        }

        private void PasteRange_Click(object sender, RoutedEventArgs e)
        {
            if (clipboard == null)
            {
                MessagePrompt.Show("Copy a keyframe range or keyframes first.", "Paste keyframe range", MessagePromptButtons.OK, MessagePromptIcon.Information);
                return;
            }

            Run("Paste keyframe range", () => ReportSkipped(Edits.PasteKeyframeRange(document, ownerId, clipboard, surface.Frame), "Paste keyframe range"));
        }
        #endregion

        //The popups close on a click outside, so the toggle buttons are cleared too
        private void Popup_Closed(object sender, EventArgs e)
        {
            if (((Popup)sender).Tag is ToggleButton toggle)
                toggle.IsChecked = false;
        }
    }
}
