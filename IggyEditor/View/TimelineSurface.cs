using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using IggyEditor.Model;
using Xv2CoreLib.Iggy;

namespace IggyEditor.View
{
    /// <summary>One depth of a timeline: the spans its objects live and the frames of their places and removes.</summary>
    public class TimelineRow
    {
        public int Depth { get; set; }
        public string Name { get; set; }
        public IggyPlace FirstPlace { get; set; }
        public List<(int Start, int End, IggyPlace Place)> Spans { get; } = new List<(int Start, int End, IggyPlace Place)>();
        public List<(int Frame, IggyTimelineCommand Command)> Keys { get; } = new List<(int Frame, IggyTimelineCommand Command)>();
    }

    /// <summary>
    /// The drawn part of the timeline panel, laid out like the Blender dope sheet: the frame ruler, the marker strip, one row per
    /// depth with keyframe dots, and the playhead. Edits go through the owning TimelineView.
    /// </summary>
    public class TimelineSurface : FrameworkElement
    {
        public const double NAME_WIDTH = 190, RULER_HEIGHT = 24, MARKER_HEIGHT = 20, ROW_HEIGHT = 20;
        private const double KEY_SIZE = 5, HIT_DISTANCE = 6, MIN_FRAME_WIDTH = 2, MAX_FRAME_WIDTH = 80;

        //Blender theme colors for the playhead and selected keyframes, so the panel reads like its dope sheet
        private static readonly Brush PlayheadBrush = Freeze(new SolidColorBrush(Color.FromRgb(0x47, 0x72, 0xB3)));
        private static readonly Brush SelectedKeyBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0xB2, 0x2E)));
        private static readonly Brush KeyBrush = Freeze(new SolidColorBrush(Color.FromRgb(0xE0, 0xE0, 0xE0)));
        private static readonly Pen KeyOutline = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0x10, 0x10, 0x10)), 1));
        private static readonly Typeface Font = new Typeface("Segoe UI");

        private enum DragKind { None, Scrub, Keys, Box, Marker, Pan }

        public TimelineView View { get; set; }
        public List<TimelineRow> Rows { get; private set; } = new List<TimelineRow>();
        public List<(int Frame, IggyFrameLabel Label)> Markers { get; private set; } = new List<(int Frame, IggyFrameLabel Label)>();
        public HashSet<IggyTimelineCommand> Selected { get; } = new HashSet<IggyTimelineCommand>();
        public IggyFrameLabel SelectedMarker { get; set; }
        public int? SelectedDepth { get; set; }
        public int FrameCount { get; private set; }
        public int Frame { get; set; }

        private double frameWidth = 14, scrollX, scrollY;
        private DragKind drag;
        private Point dragStart, dragNow;
        private bool dragMoved, addToSelection;
        private IggyTimelineCommand pressedKey;
        private int pressedKeyFrame;
        private string lastToolTip;
        private bool fitPending;

        public TimelineSurface()
        {
            Focusable = true;
            ClipToBounds = true;
            Edits.Spread.Selected = Selected;
            ToolTipService.SetInitialShowDelay(this, 400);
        }

        private static T Freeze<T>(T item) where T : Freezable
        {
            item.Freeze();
            return item;
        }

        private Brush Theme(string key) => TryFindResource(key) as Brush ?? Brushes.Gray;

        #region Data
        public void Load(IggyDocument document, List<IggyTimelineCommand> commands, int frame)
        {
            Rows = new List<TimelineRow>();
            Markers = new List<(int Frame, IggyFrameLabel Label)>();
            FrameCount = commands == null ? 0 : Math.Max(1, IggyTimeline.GetFrameCount(commands));
            Frame = frame;

            if (commands != null)
            {
                var rows = new SortedDictionary<int, TimelineRow>();
                int current = 0;

                foreach (IggyTimelineCommand command in commands)
                {
                    switch (command)
                    {
                        case IggyShowFrame:
                            current++;
                            break;
                        case IggyFrameLabel label:
                            Markers.Add((Math.Min(current, FrameCount - 1), label));
                            break;
                        case IggyPlace place when place.Depth != 0:
                            TimelineRow row = GetRow(rows, place.Depth);

                            if (place.CreatesObject)
                            {
                                CloseSpan(row, current);
                                row.Spans.Add((current, -1, place));
                                row.FirstPlace ??= place;
                                row.Name ??= GetObjectName(document, place);
                            }

                            row.Keys.Add((current, place));
                            break;
                        case IggyRemove remove:
                            TimelineRow removed = GetRow(rows, remove.Depth);
                            CloseSpan(removed, current);
                            removed.Keys.Add((current, remove));
                            break;
                    }
                }

                foreach (TimelineRow row in rows.Values)
                {
                    CloseSpan(row, FrameCount);
                    row.Name ??= "Moves only";
                }

                Rows = rows.Values.ToList();
            }

            var all = new HashSet<IggyTimelineCommand>(commands ?? new List<IggyTimelineCommand>());
            Selected.RemoveWhere(command => !all.Contains(command));

            if (SelectedMarker != null && !all.Contains(SelectedMarker))
                SelectedMarker = null;

            ClampScroll();
            InvalidateVisual();
        }

        private static TimelineRow GetRow(SortedDictionary<int, TimelineRow> rows, int depth)
        {
            if (!rows.TryGetValue(depth, out TimelineRow row))
                rows[depth] = row = new TimelineRow() { Depth = depth };

            return row;
        }

        private static void CloseSpan(TimelineRow row, int frame)
        {
            int last = row.Spans.Count - 1;

            if (last >= 0 && row.Spans[last].End < 0)
                row.Spans[last] = (row.Spans[last].Start, frame, row.Spans[last].Place);
        }

        private static string GetObjectName(IggyDocument document, IggyPlace place)
        {
            if (place.Name != null)
                return place.Name;

            var placed = document.GetPlacedRecord(place);

            if (placed == null)
                return place.ClassName ?? "Not found";

            int id = placed.Value.CharacterId;
            return placed.Value.Document.GetExportName(id) ?? $"{RecordInfo.GetTypeName(placed.Value.Document.GetRecord(id))} {id}";
        }

        public IEnumerable<(int Frame, IggyTimelineCommand Command)> GetSelectedKeys() => Rows.SelectMany(row => row.Keys).Where(key => Selected.Contains(key.Command));
        #endregion

        #region Layout
        private double FrameX(double frame) => NAME_WIDTH + frame * frameWidth - scrollX;

        private int XToFrame(double x) => (int)Math.Floor((x - NAME_WIDTH + scrollX) / frameWidth);

        private int ClampFrame(int frame) => Math.Max(0, Math.Min(FrameCount - 1, frame));

        private double RowsTop => RULER_HEIGHT + MARKER_HEIGHT;

        private double RowY(int index) => RowsTop + index * ROW_HEIGHT - scrollY;

        private int YToRow(double y) => (int)Math.Floor((y - RowsTop + scrollY) / ROW_HEIGHT);

        private void ClampScroll()
        {
            double contentWidth = FrameCount * frameWidth, viewWidth = Math.Max(0, ActualWidth - NAME_WIDTH);
            scrollX = Math.Max(0, Math.Min(scrollX, contentWidth - viewWidth + 2 * frameWidth));
            double contentHeight = Rows.Count * ROW_HEIGHT, viewHeight = Math.Max(0, ActualHeight - RowsTop);
            scrollY = Math.Max(0, Math.Min(scrollY, contentHeight - viewHeight));
        }

        public void FitFrames()
        {
            //The panel has no width before its first layout, so the fit waits for it
            fitPending = ActualWidth <= NAME_WIDTH;

            if (fitPending)
                return;

            frameWidth = Math.Max(MIN_FRAME_WIDTH, Math.Min(MAX_FRAME_WIDTH, (ActualWidth - NAME_WIDTH - 20) / Math.Max(1, FrameCount)));
            scrollX = 0;
            InvalidateVisual();
        }

        //Scrolls only when the playhead leaves the view, so playback and stepping do not jump the panel on every frame
        public void ShowFrame(int frame)
        {
            double x = FrameX(frame);

            if (x < NAME_WIDTH || x + frameWidth > ActualWidth)
                scrollX = Math.Max(0, frame * frameWidth - (ActualWidth - NAME_WIDTH) / 3);

            ClampScroll();
        }

        protected override Size MeasureOverride(Size availableSize) => new Size(0, 0);

        protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
        {
            base.OnRenderSizeChanged(sizeInfo);

            if (fitPending)
                FitFrames();

            ClampScroll();
        }
        #endregion

        #region Drawing
        protected override void OnRender(DrawingContext context)
        {
            double width = ActualWidth, height = ActualHeight;
            Brush text = Theme("MahApps.Brushes.Text"), gray = Theme("MahApps.Brushes.Gray5"), accent = Theme("MahApps.Brushes.Accent");
            context.DrawRectangle(Theme("MahApps.Brushes.ThemeBackground"), null, new Rect(0, 0, width, height));

            if (FrameCount == 0)
            {
                DrawText(context, "Select the main timeline or a sprite to see its frames.", 8, 6, gray, 12);
                return;
            }

            int step = GetLabelStep();
            int firstFrame = Math.Max(0, XToFrame(NAME_WIDTH)), lastFrame = Math.Min(FrameCount - 1, XToFrame(width) + 1);
            var lineBrush = Theme("MahApps.Brushes.Gray8");
            var thin = Freeze(new Pen(lineBrush, 1));

            context.PushClip(new RectangleGeometry(new Rect(NAME_WIDTH, 0, Math.Max(0, width - NAME_WIDTH), height)));

            //Frames after the last one are darker, as in Blender outside the scene range
            double end = FrameX(FrameCount);

            if (end < width)
                context.DrawRectangle(Theme("MahApps.Brushes.Gray10"), null, new Rect(end, 0, width - end, height));

            for (int index = 0; index < Rows.Count; index++)
            {
                double y = RowY(index);

                if (y + ROW_HEIGHT < RowsTop || y > height)
                    continue;

                TimelineRow row = Rows[index];

                if (row.Depth == SelectedDepth)
                    context.DrawRectangle(Theme("MahApps.Brushes.Accent4"), null, new Rect(NAME_WIDTH, y, Math.Min(end, width) - NAME_WIDTH, ROW_HEIGHT));
                else if (index % 2 == 1)
                    context.DrawRectangle(Theme("MahApps.Brushes.Gray10"), null, new Rect(NAME_WIDTH, y, Math.Min(end, width) - NAME_WIDTH, ROW_HEIGHT));

                foreach (var span in row.Spans)
                {
                    double left = FrameX(span.Start) + frameWidth / 2, right = FrameX(span.End) - frameWidth / 2;

                    if (right >= left)
                        context.DrawRoundedRectangle(gray, null, new Rect(left, y + ROW_HEIGHT / 2 - 2, right - left, 4), 2, 2);
                }
            }

            for (int frame = firstFrame; frame <= lastFrame; frame++)
            {
                if (frame == 0 || (frame + 1) % step == 0)
                    context.DrawLine(thin, new Point(Snap(FrameX(frame + 0.5)), RowsTop), new Point(Snap(FrameX(frame + 0.5)), height));
            }

            DrawKeys(context, height);
            DrawMarkers(context, height, text, gray);

            context.DrawRectangle(Theme("MahApps.Brushes.Gray10"), null, new Rect(NAME_WIDTH, 0, width - NAME_WIDTH, RULER_HEIGHT));

            //Frame numbers are one-based, so the labels are 1 and the multiples of step
            for (int frame = firstFrame; frame <= lastFrame; frame++)
            {
                if (frame != 0 && (frame + 1) % step != 0)
                    continue;

                double x = FrameX(frame + 0.5);
                context.DrawLine(thin, new Point(Snap(x), RULER_HEIGHT - 5), new Point(Snap(x), RULER_HEIGHT));
                DrawText(context, (frame + 1).ToString(), x, 4, gray, 11, center: true);
            }

            if (drag == DragKind.Box && dragMoved)
            {
                var box = new Rect(dragStart, dragNow);
                var pen = new Pen(accent, 1) { DashStyle = new DashStyle(new double[] { 3, 2 }, 0) };
                var fill = accent.Clone();
                fill.Opacity = 0.15;
                context.DrawRectangle(fill, pen, box);
            }

            DrawPlayhead(context, height);
            context.Pop();
            DrawNames(context, height, text, gray);
        }

        private static double Snap(double value) => Math.Round(value) + 0.5;

        private int GetLabelStep()
        {
            foreach (int step in new[] { 1, 2, 5, 10, 20, 50, 100, 200, 500 })
            {
                if (step * frameWidth >= 36)
                    return step;
            }

            return 1000;
        }

        private int GetDragDelta() => (int)Math.Round((dragNow.X - dragStart.X) / frameWidth);

        private void DrawKeys(DrawingContext context, double height)
        {
            int delta = drag == DragKind.Keys && dragMoved ? GetDragDelta() : 0;

            for (int index = 0; index < Rows.Count; index++)
            {
                double y = RowY(index) + ROW_HEIGHT / 2;

                if (y + ROW_HEIGHT < RowsTop || y - ROW_HEIGHT > height)
                    continue;

                foreach (var key in Rows[index].Keys)
                {
                    bool selected = Selected.Contains(key.Command);
                    double x = FrameX(key.Frame + (selected ? delta : 0) + 0.5);

                    if (x < NAME_WIDTH - KEY_SIZE || x > ActualWidth + KEY_SIZE)
                        continue;

                    Brush fill = selected ? SelectedKeyBrush : KeyBrush;

                    switch (key.Command)
                    {
                        case IggyRemove:
                            context.DrawRectangle(fill, KeyOutline, new Rect(x - 1.5, y - KEY_SIZE - 1, 3, 2 * KEY_SIZE + 2));
                            break;
                        case IggyPlace place:
                            //The place that creates the object is drawn larger, like a Blender keyframe next to a breakdown
                            double size = place.CreatesObject ? KEY_SIZE + 1 : KEY_SIZE - 0.5;
                            var diamond = new StreamGeometry();

                            using (StreamGeometryContext geometry = diamond.Open())
                            {
                                geometry.BeginFigure(new Point(x, y - size), true, true);
                                geometry.PolyLineTo(new[] { new Point(x + size, y), new Point(x, y + size), new Point(x - size, y) }, true, true);
                            }

                            context.DrawGeometry(fill, KeyOutline, Freeze(diamond));
                            break;
                    }
                }
            }
        }

        private void DrawMarkers(DrawingContext context, double height, Brush text, Brush gray)
        {
            var dashed = Freeze(new Pen(gray, 1) { DashStyle = new DashStyle(new double[] { 3, 3 }, 0) });
            int delta = drag == DragKind.Marker && dragMoved ? GetDragDelta() : 0;

            for (int index = 0; index < Markers.Count; index++)
            {
                var marker = Markers[index];
                bool selected = marker.Label == SelectedMarker;
                double x = FrameX(ClampFrame(marker.Frame + (selected ? delta : 0)) + 0.5);
                //A name stops before the next marker, so close markers stay readable
                double room = index + 1 < Markers.Count ? FrameX(Markers[index + 1].Frame + 0.5) - x - 12 : 400;
                double top = RULER_HEIGHT + 3;
                context.DrawLine(dashed, new Point(Snap(x), top + 9), new Point(Snap(x), height));
                var triangle = new StreamGeometry();

                using (StreamGeometryContext geometry = triangle.Open())
                {
                    geometry.BeginFigure(new Point(x - 5, top), true, true);
                    geometry.PolyLineTo(new[] { new Point(x + 5, top), new Point(x, top + 8) }, true, true);
                }

                context.DrawGeometry(selected ? Brushes.White : gray, null, Freeze(triangle));
                FormattedText name = MakeText(marker.Label.Name, 11, selected ? Brushes.White : text);
                name.MaxLineCount = 1;
                name.Trimming = TextTrimming.CharacterEllipsis;

                if (room > 8)
                {
                    name.MaxTextWidth = room;
                    context.DrawText(name, new Point(x + 7, top - 2));
                }
            }
        }

        private void DrawPlayhead(DrawingContext context, double height)
        {
            double x = FrameX(Frame + 0.5);
            var pen = Freeze(new Pen(PlayheadBrush, 2));
            context.DrawLine(pen, new Point(x, RULER_HEIGHT), new Point(x, height));
            var label = MakeText((Frame + 1).ToString(), 11, Brushes.White);
            double boxWidth = Math.Max(22, label.Width + 10);
            context.DrawRoundedRectangle(PlayheadBrush, null, new Rect(x - boxWidth / 2, 2, boxWidth, RULER_HEIGHT - 4), 4, 4);
            context.DrawText(label, new Point(x - label.Width / 2, (RULER_HEIGHT - label.Height) / 2));
        }

        private void DrawNames(DrawingContext context, double height, Brush text, Brush gray)
        {
            context.DrawRectangle(Theme("MahApps.Brushes.Gray10"), null, new Rect(0, 0, NAME_WIDTH, height));
            context.PushClip(new RectangleGeometry(new Rect(0, RowsTop, NAME_WIDTH, Math.Max(0, height - RowsTop))));

            for (int index = 0; index < Rows.Count; index++)
            {
                double y = RowY(index);

                if (y + ROW_HEIGHT < RowsTop || y > height)
                    continue;

                TimelineRow row = Rows[index];

                if (row.Depth == SelectedDepth)
                    context.DrawRectangle(Theme("MahApps.Brushes.Accent3"), null, new Rect(0, y, NAME_WIDTH, ROW_HEIGHT));

                DrawText(context, row.Depth.ToString(), 6, y + 3, gray, 11);
                var name = MakeText(row.Name, 12, text);
                name.MaxTextWidth = NAME_WIDTH - 40;
                name.MaxLineCount = 1;
                name.Trimming = TextTrimming.CharacterEllipsis;
                context.DrawText(name, new Point(34, y + 2));
            }

            context.Pop();
            DrawText(context, "Markers", 6, RULER_HEIGHT + 2, gray, 11);
            context.DrawLine(new Pen(Theme("MahApps.Brushes.Gray8"), 1), new Point(NAME_WIDTH - 0.5, 0), new Point(NAME_WIDTH - 0.5, height));
        }

        private FormattedText MakeText(string value, double size, Brush brush)
        {
            return new FormattedText(value ?? "", CultureInfo.CurrentCulture, FlowDirection.LeftToRight, Font, size, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        }

        private void DrawText(DrawingContext context, string value, double x, double y, Brush brush, double size, bool center = false)
        {
            FormattedText formatted = MakeText(value, size, brush);
            context.DrawText(formatted, new Point(center ? x - formatted.Width / 2 : x, y));
        }
        #endregion

        #region Hit testing
        private (int Frame, IggyTimelineCommand Command)? HitKey(Point point)
        {
            int index = YToRow(point.Y);

            if (point.Y < RowsTop || index < 0 || index >= Rows.Count)
                return null;

            var hits = Rows[index].Keys.Where(key => Math.Abs(FrameX(key.Frame + 0.5) - point.X) <= Math.Max(HIT_DISTANCE, frameWidth / 2)).ToList();
            return hits.Count == 0 ? null : hits.OrderBy(key => Math.Abs(FrameX(key.Frame + 0.5) - point.X)).First();
        }

        private (int Frame, IggyFrameLabel Label)? HitMarker(Point point)
        {
            var hits = Markers.Where(marker => Math.Abs(FrameX(marker.Frame + 0.5) - point.X) <= HIT_DISTANCE + 2).ToList();
            return hits.Count == 0 ? null : hits.First();
        }

        private TimelineRow HitRow(Point point)
        {
            int index = YToRow(point.Y);
            return point.Y >= RowsTop && index >= 0 && index < Rows.Count ? Rows[index] : null;
        }

        public int FrameAt(Point point) => ClampFrame(XToFrame(point.X));

        public IggyFrameLabel MarkerAt(Point point) => point.Y >= RULER_HEIGHT && point.Y < RowsTop ? HitMarker(point)?.Label : null;
        #endregion

        #region Input
        protected override void OnMouseDown(MouseButtonEventArgs e)
        {
            base.OnMouseDown(e);

            if (FrameCount == 0)
                return;

            Focus();
            Point point = e.GetPosition(this);
            dragStart = dragNow = point;
            dragMoved = false;

            switch (e.ChangedButton)
            {
                case MouseButton.Middle:
                    drag = DragKind.Pan;
                    CaptureMouse();
                    return;
                case MouseButton.Right:
                    //The context menu works on what is under the mouse, like a left click
                    var key = HitKey(point);

                    if (key.HasValue && !Selected.Contains(key.Value.Command))
                    {
                        Selected.Clear();
                        Selected.Add(key.Value.Command);
                    }

                    if (MarkerAt(point) is IggyFrameLabel marker)
                        SelectedMarker = marker;

                    InvalidateVisual();
                    return;
                case MouseButton.Left:
                    break;
                default:
                    return;
            }

            addToSelection = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

            if (point.Y < RULER_HEIGHT && point.X >= NAME_WIDTH)
            {
                drag = DragKind.Scrub;
                View.Scrub(FrameAt(point));
            }
            else if (point.Y < RowsTop)
            {
                var marker = point.X >= NAME_WIDTH ? HitMarker(point) : null;
                SelectedMarker = marker?.Label;

                if (marker.HasValue && e.ClickCount == 2)
                    View.RenameMarker(marker.Value.Label);
                else if (marker.HasValue)
                    drag = DragKind.Marker;
                else if (e.ClickCount == 2 && point.X >= NAME_WIDTH)
                    View.AddMarker(FrameAt(point));
            }
            else if (point.X < NAME_WIDTH)
            {
                TimelineRow row = HitRow(point);

                if (row != null)
                    View.SelectRow(row, e.ClickCount == 2);
            }
            else
            {
                var key = HitKey(point);
                TimelineRow row = HitRow(point);

                if (key.HasValue)
                {
                    pressedKey = key.Value.Command;
                    pressedKeyFrame = key.Value.Frame;

                    if (addToSelection && Selected.Contains(pressedKey))
                    {
                        Selected.Remove(pressedKey);
                        pressedKey = null;
                    }
                    else
                    {
                        if (!addToSelection && !Selected.Contains(pressedKey))
                            Selected.Clear();

                        Selected.Add(pressedKey);
                        drag = DragKind.Keys;
                    }
                }
                else if (e.ClickCount == 2 && row != null)
                {
                    View.SelectRow(row, true);
                }
                else
                {
                    drag = DragKind.Box;
                }
            }

            if (drag != DragKind.None)
                CaptureMouse();

            InvalidateVisual();
            e.Handled = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Point point = e.GetPosition(this);

            if (drag == DragKind.None)
            {
                UpdateToolTip(point);
                return;
            }

            if (!dragMoved && Math.Abs(point.X - dragStart.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(point.Y - dragStart.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;

            switch (drag)
            {
                case DragKind.Pan:
                    scrollX -= point.X - dragNow.X;
                    scrollY -= point.Y - dragNow.Y;
                    ClampScroll();
                    break;
                case DragKind.Scrub:
                    View.Scrub(FrameAt(point));
                    break;
            }

            dragMoved = true;
            dragNow = point;
            InvalidateVisual();
        }

        protected override void OnMouseUp(MouseButtonEventArgs e)
        {
            base.OnMouseUp(e);

            if (drag == DragKind.None)
                return;

            DragKind finished = drag;
            drag = DragKind.None;
            ReleaseMouseCapture();
            Point point = e.GetPosition(this);
            int delta = GetDragDelta();

            switch (finished)
            {
                case DragKind.Keys when dragMoved && delta != 0:
                    View.MoveSelectedKeys(delta);
                    break;
                case DragKind.Keys:
                    //A click on one key shows its frame, so the property panel edits that keyframe
                    if (pressedKey != null && !addToSelection)
                    {
                        Selected.Clear();
                        Selected.Add(pressedKey);
                        View.SelectKey(pressedKeyFrame, HitRow(dragStart));
                    }
                    break;
                case DragKind.Marker when dragMoved && delta != 0 && SelectedMarker != null:
                    int frame = Markers.First(marker => marker.Label == SelectedMarker).Frame;
                    View.MoveMarker(SelectedMarker, ClampFrame(frame + delta));
                    break;
                case DragKind.Box when dragMoved:
                    var box = new Rect(dragStart, point);

                    if (!addToSelection)
                        Selected.Clear();

                    for (int index = 0; index < Rows.Count; index++)
                    {
                        double y = RowY(index) + ROW_HEIGHT / 2;

                        foreach (var key in Rows[index].Keys.Where(key => box.Contains(new Point(FrameX(key.Frame + 0.5), y))))
                            Selected.Add(key.Command);
                    }
                    break;
                case DragKind.Box:
                    if (!addToSelection)
                        Selected.Clear();

                    TimelineRow row = HitRow(point);

                    if (row != null)
                        View.SelectRow(row, false);
                    break;
            }

            pressedKey = null;
            InvalidateVisual();
        }

        protected override void OnLostMouseCapture(MouseEventArgs e)
        {
            base.OnLostMouseCapture(e);

            if (drag != DragKind.None)
            {
                drag = DragKind.None;
                InvalidateVisual();
            }
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            View.HandleKey(e);
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            base.OnMouseWheel(e);
            Point point = e.GetPosition(this);

            switch (Keyboard.Modifiers)
            {
                case ModifierKeys.Control:
                    //Zoom around the frame under the mouse
                    double frameAtMouse = (point.X - NAME_WIDTH + scrollX) / frameWidth;
                    frameWidth = Math.Max(MIN_FRAME_WIDTH, Math.Min(MAX_FRAME_WIDTH, frameWidth * (e.Delta > 0 ? 1.25 : 0.8)));
                    scrollX = frameAtMouse * frameWidth - (point.X - NAME_WIDTH);
                    break;
                case ModifierKeys.Shift:
                    scrollX -= e.Delta / 2.0;
                    break;
                default:
                    scrollY -= e.Delta / 120.0 * ROW_HEIGHT * 2;
                    break;
            }

            ClampScroll();
            InvalidateVisual();
            e.Handled = true;
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            View.HoverText = null;
        }

        //A row name can be cut at NAME_WIDTH, so it gets a tooltip. Keyframe and marker details go to the timeline status text.
        private void UpdateToolTip(Point point)
        {
            string tip = point.X < NAME_WIDTH && HitRow(point) is TimelineRow row ? $"Depth {row.Depth}: {row.Name}" : null;
            var key = HitKey(point);
            var marker = MarkerAt(point);
            string hover = null;

            if (marker != null)
            {
                hover = $"Marker \"{marker.Name}\", frame {Markers.First(item => item.Label == marker).Frame + 1}";
            }
            else if (key.HasValue)
            {
                hover = key.Value.Command switch
                {
                    IggyRemove remove => $"Frame {key.Value.Frame + 1}, depth {remove.Depth}: remove",
                    IggyPlace place => $"Frame {key.Value.Frame + 1}, depth {place.Depth}: {(place.CreatesObject ? "place" : "move")}{DescribeFlags(place)}",
                    _ => null
                };
            }

            View.HoverText = hover;

            if (tip != lastToolTip)
            {
                lastToolTip = tip;
                ToolTip = tip;
            }
        }

        private static string DescribeFlags(IggyPlace place)
        {
            var parts = new List<string>();

            if ((place.Flags & IggyPlace.FLAG_MATRIX) != 0)
                parts.Add("matrix");
            if ((place.Flags & IggyPlace.FLAG_COLOR_TRANSFORM) != 0)
                parts.Add("color transform");
            if ((place.Flags & IggyPlace.FLAG_NAME) != 0)
                parts.Add($"name {place.Name}");
            if (place.BlendMode != IggyPlace.BLEND_UNCHANGED)
                parts.Add("blend mode");

            return parts.Count > 0 ? $" ({string.Join(", ", parts)})" : "";
        }
        #endregion
    }
}
