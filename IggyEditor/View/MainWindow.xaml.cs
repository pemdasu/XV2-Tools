using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using IggyEditor.Model;
using IggyEditor.Preview;
using IggyEditor.Rendering;
using IggyEditor.ViewModel;
using LB_Common.Forms;
using LB_Common.Mvvm;
using Microsoft.Win32;
using Xv2CoreLib.Iggy;
using Xv2CoreLib.Resource.App;
using Xv2CoreLib.IggyTexture;
using Xv2CoreLib.Resource.UndoRedo;

namespace IggyEditor.View
{
    public partial class MainWindow : AutoObservableWindow
    {
        private const string MOVIE_FILTER = "Iggy movie (*.iggy)|*.iggy";
        private const string TEXTURE_FILTER = "Texture (*.dds, *.png)|*.dds;*.png";
        private const string FONT_FILTER = "TrueType or OpenType font (*.ttf, *.otf)|*.ttf;*.otf";

        private IggyDocument document;
        private List<IggyTimelineCommand> commands;
        //Owner of commands: IggyDocument.ROOT_TIMELINE or a sprite ID
        private int timelineOwner;
        //Owners of the timelines opened from the main timeline down to the shown one, for the breadcrumb
        private List<int> timelinePath = new List<int>();
        private int frameCount;
        private TreeNode selectedNode;
        //The objects on the shown frame of the shown timeline, and the one picked on the canvas or the timeline
        private List<DisplayObject> layers = new List<DisplayObject>();
        private DisplayObject selectedObject;
        private int frame;
        private string textureLanguage;
        private bool showGamePreview;
        private bool refreshQueued;
        private int textureKey;
        private Point? treeDragStart;
        private TreeNode treeDragNode, pendingNode;
        private string toolTab = "Timeline";
        //A DisplayObject or a character ID of the open movie. Load clears it.
        private object clipboard;
        //The ABC tree is the biggest tree, so it is built again only when the code changed
        private Xv2CoreLib.ABC.Abc abcTreeSource;

        public string WindowTitle => document == null ? "Iggy Editor" : $"Iggy Editor - {Path.GetFileName(document.Path)} ({(IsXv1Movie ? "XV1" : "XV2")}){(document.Unsaved ? " *" : "")}";
        public bool HasDocument => document != null;
        public bool IsXv1Movie => document?.Movie.Layout == IggyLayout.Bits32;
        public bool IsXv2Movie => document?.Movie.Layout == IggyLayout.Bits64;
        public List<string> TextureLanguages { get; private set; } = new List<string>();
        public bool HasTextureLanguages => TextureLanguages.Count > 0;
        public Dictionary<string, List<TreeNode>> Trees { get; private set; } = new Dictionary<string, List<TreeNode>>();
        public bool ShowClipButton => toolTab == "Timeline" || toolTab == "Sprites";
        public bool ShowTextButton => toolTab == "Timeline" || toolTab == "Texts";
        public bool ShowBitmapButton => toolTab == "Timeline" || toolTab == "Bitmaps";
        public bool ShowReplaceButton => toolTab == "Bitmaps";
        public bool ShowFontButtons => toolTab == "Fonts";
        public MovieViewModel MovieProperties { get; private set; }
        public TextureViewModel TextureProperties { get; private set; }
        public AbcClassViewModel AbcClassProperties { get; private set; }
        public PlacementViewModel PlacementProperties { get; private set; }
        public RecordViewModel RecordProperties { get; private set; }
        public string CanvasStatus { get; private set; }

        public int Frame
        {
            get => frame;
            set
            {
                if (value < 0 || value == frame || value >= frameCount)
                    return;

                frame = value;
                canvas.Frame = value;
                timeline.Frame = value;
                RefreshLayers();
            }
        }

        private void SelectObject(DisplayObject item)
        {
            selectedObject = item;
            canvas.SelectedObject = item;
            timeline.SelectedObject = item;
            timeline.SelectedDepth = item?.Depth;
            UpdateProperties(keepRecord: true);
        }

        public bool NestedAtRestFrame
        {
            get => canvas.NestedAtRestFrame;
            set => canvas.NestedAtRestFrame = value;
        }

        /// <summary>
        /// Language code of the .iggytex files (name_code.iggytex) and font libraries to load. Movies without that .iggytex use name.iggytex.
        /// </summary>
        public string TextureLanguage
        {
            get => textureLanguage;
            set
            {
                if (value == textureLanguage || document == null)
                    return;

                if (document.TexturesChanged && document.Unsaved && !ConfirmDiscard("The unsaved texture edits are lost when other texture files are loaded."))
                {
                    NotifyPropertyChanged(nameof(TextureLanguage));
                    return;
                }

                textureLanguage = value;
                document.LoadLibraries(value);
                document.LoadTextures(value);
                document.ChangedTextures.Clear();
                UndoManager.Instance.Clear();
                canvas.Document = document;
                SetTrees(BuildTrees(document));
                NotifyPropertyChanged(nameof(TextureLanguage));

                //A texture node belongs to the old .iggytex, so the main timeline is shown instead
                Select(selectedNode == null || selectedNode.Texture != null ? RootNode : selectedNode);
                UpdateGamePreview();
            }
        }

        public bool ShowGamePreview
        {
            get => showGamePreview;
            set
            {
                if (value == showGamePreview)
                    return;

                showGamePreview = value;
                UpdateGamePreview();
                NotifyPropertyChanged(nameof(ShowGamePreview));
            }
        }

        public bool ShowCode
        {
            get => codeView.Visibility == Visibility.Visible;
            set
            {
                codeView.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
                NotifyPropertyChanged(nameof(ShowCode));
            }
        }

        public RelayCommand UndoCommand { get; }
        public RelayCommand RedoCommand { get; }

        public MainWindow()
        {
            UndoCommand = new RelayCommand(() => RunUndo(UndoManager.Instance.Undo), UndoManager.Instance.CanUndo);
            RedoCommand = new RelayCommand(() => RunUndo(UndoManager.Instance.Redo), UndoManager.Instance.CanRedo);
            UndoManager.Instance.UndoCommand.CanExecuteChanged += (sender, e) => UndoCommand.NotifyCanExecuteChanged();
            UndoManager.Instance.RedoCommand.CanExecuteChanged += (sender, e) => RedoCommand.NotifyCanExecuteChanged();
            InitializeComponent();
            LogView.LineOpened += entry =>
            {
                ShowCode = true;
                codeView.GoTo(entry.File, entry.Line);
            };
            DataContext = this;
            timeline.FrameChanged += value => Frame = value;
            timeline.RowSelected += depth => SelectObject(layers.FirstOrDefault(layer => layer.Depth == depth));
            timeline.SpriteOpened += OpenSprite;
            timeline.CrumbClicked += index => OpenTimeline(timelinePath[index], timelinePath.Take(index + 1).ToList());
            canvas.PlaceClicked += Canvas_PlaceClicked;
            canvas.TransformFinished += Canvas_TransformFinished;
            canvas.RecordDropped += Canvas_RecordDropped;
            canvas.TextureFailed += message =>
            {
                CanvasStatus = message;
                NotifyPropertyChanged(nameof(CanvasStatus));
            };
            UndoManager.Instance.UndoOrRedoCalled += (sender, e) => document?.RaiseChanged();
            KeyDown += Window_KeyDown;
        }

        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            string path = Environment.GetCommandLineArgs().Skip(1).FirstOrDefault(arg => Path.GetExtension(arg).Equals(".iggy", StringComparison.OrdinalIgnoreCase));

            if (path != null)
                Load(path, MovieSource.Disk);
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            if (HasUnsavedWork() && !ConfirmDiscard("The movie has unsaved changes."))
                e.Cancel = true;
        }

        //Undo and redo rebuild the ABC text from the movie code, so unapplied ABC edits would be lost
        private void RunUndo(Action undoOrRedo)
        {
            if (codeView.HasUnappliedAbcEdits && MessagePrompt.Show("The ABC text in the code panel has edits that are not applied. Undo and redo rebuild that text from the movie code. Drop the ABC edits?",
                "Unapplied ABC edits", MessagePromptButtons.YesNo, MessagePromptIcon.Warning) != MessagePromptResult.Yes)
                return;

            undoOrRedo();
        }

        private bool HasUnsavedWork() => document != null && (document.Unsaved || codeView.HasUnappliedEdits);

        private bool ConfirmDiscard(string message)
        {
            return MessagePrompt.Show(message + " Continue without saving?", "Unsaved changes", MessagePromptButtons.YesNo, MessagePromptIcon.Warning) == MessagePromptResult.Yes;
        }

        #region Load
        private void Open_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog() { Filter = MOVIE_FILTER, Title = "Open Iggy movie" };

            if (dialog.ShowDialog(this) == true)
                Load(dialog.FileName, MovieSource.Disk);
        }

        private void Settings_Click(object sender, RoutedEventArgs e)
        {
            new SettingsWindow(this).ShowDialog();
            codeView.UpdateState();
        }

        private void OpenFromGame_Click(object sender, RoutedEventArgs e)
        {
            var game = (Xv2CoreLib.BCS.Version)((FrameworkElement)sender).Tag;
            List<string> movies;

            //The XV1 folder is asked once and saved in the shared LB tools settings
            if (game == Xv2CoreLib.BCS.Version.XV1 && !MovieSource.IsXv1Directory(SettingsManager.Instance.Settings.IggyEditor_Xv1Directory) && !SettingsWindow.PickXv1Folder(this))
                return;

            try
            {
                movies = MovieSource.GetGameMovies(game);
            }
            catch (Exception ex)
            {
                string fix = game == Xv2CoreLib.BCS.Version.XV1 ? "Check the Xenoverse 1 folder in File > Settings." : "Set the Xenoverse 2 folder in File > Settings.";
                MessagePrompt.Show($"Could not read the game data. {fix}", "Open from game", MessagePromptButtons.OK, MessagePromptIcon.Error, ex.Message);
                return;
            }

            var selector = new ItemSelector(movies.Select((path, index) => new Item(index, path)), "movie");
            selector.SetColumnNames("#", "Movie");
            selector.SetBooleanParameter("Only Load From CPK", null);
            selector.ShowDialog();

            if (selector.SelectedItem != null)
                Load(selector.SelectedItem.Name, new MovieSource(true, selector.BooleanParameter, game));
        }

        private void Window_Drop(object sender, DragEventArgs e)
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
                Load(files[0], MovieSource.Disk);
        }

        private void Load(string path, MovieSource source)
        {
            if (HasUnsavedWork() && !ConfirmDiscard("The open movie has unsaved changes."))
                return;

            IggyDocument loaded;
            List<string> languages;
            string language;

            try
            {
                //When the libraries depend on the language, GetLanguages lists all languages, so this is the language picked below
                string defaultLanguage = SettingsManager.Instance.Settings.IggyEditor_DefaultLanguage;
                string wanted = textureLanguage ?? defaultLanguage;
                loaded = new IggyDocument(path, source, wanted);
                languages = loaded.GetLanguages();
                language = languages.Contains(wanted) ? wanted : languages.Contains(defaultLanguage) ? defaultLanguage : languages.FirstOrDefault();
                loaded.LoadTextures(language);
            }
            catch (Exception ex)
            {
                MessagePrompt.Show($"Could not open {source.Describe(path)}.", "Open failed", MessagePromptButtons.OK, MessagePromptIcon.Error, ex.Message);
                return;
            }

            document = loaded;
            clipboard = null;
            document.Changed += (sender, e) => QueueRefresh();
            UndoManager.Instance.Clear();
            canvas.HiddenPlaces.Clear();
            TextureLanguages = languages;
            textureLanguage = language;
            timeline.StopPlaying();
            NotifyPropertyChanged(nameof(TextureLanguages));
            NotifyPropertyChanged(nameof(HasTextureLanguages));
            NotifyPropertyChanged(nameof(TextureLanguage));
            NotifyPropertyChanged(nameof(HasDocument));
            NotifyPropertyChanged(nameof(IsXv1Movie));
            NotifyPropertyChanged(nameof(IsXv2Movie));
            canvas.Document = document;
            codeView.Document = document;
            textureKey = GetTextureKey();
            SetTrees(BuildTrees(document));
            NotifyPropertyChanged(nameof(WindowTitle));
            Select(RootNode);
            UpdateGamePreview();
        }

        /// <summary>Shows the game preview or the canvas. The preview reopens the current movie.</summary>
        private void UpdateGamePreview()
        {
            canvas.Visibility = showGamePreview ? Visibility.Collapsed : Visibility.Visible;
            gamePreview.Visibility = showGamePreview ? Visibility.Visible : Visibility.Collapsed;

            if (showGamePreview && document != null)
                gamePreview.Open(document);
            else
                gamePreview.Stop();
        }

        private TreeNode RootNode => Trees["Timeline"][0];

        private void SetTrees(Dictionary<string, List<TreeNode>> trees)
        {
            foreach (var tree in trees.Where(tree => Trees.ContainsKey(tree.Key)))
                KeepExpanded(Trees[tree.Key], tree.Value);

            Trees = trees;
            NotifyPropertyChanged(nameof(Trees));

            foreach (TabItem tab in recordTabs.Items)
                tab.Visibility = trees[(string)tab.Tag].Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void ToolTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!(e.OriginalSource is TabControl))
                return;

            string tab = (string)(toolTabs.SelectedItem as TabItem)?.Tag;
            toolTab = tab == "Records" ? (string)(recordTabs.SelectedItem as TabItem)?.Tag : tab;
            NotifyPropertyChanged(nameof(ShowClipButton));
            NotifyPropertyChanged(nameof(ShowTextButton));
            NotifyPropertyChanged(nameof(ShowBitmapButton));
            NotifyPropertyChanged(nameof(ShowReplaceButton));
            NotifyPropertyChanged(nameof(ShowFontButtons));
        }

        //Keys are the Tag of the toolbox tabs
        private Dictionary<string, List<TreeNode>> BuildTrees(IggyDocument document)
        {
            var root = new TreeNode() { Header = IggyDocument.ROOT_TIMELINE_NAME, IsRootTimeline = true, IsExpanded = true };
            AddPlaceNodes(document, root, document.RootTimeline);
            var trees = new Dictionary<string, List<TreeNode>>() { ["Timeline"] = new List<TreeNode>() { root } };
            var tabs = new[] { ("Sprites", RecordType.Sprite), ("Shapes", RecordType.Shape), ("Morphs", RecordType.MorphShape), ("Bitmaps", RecordType.Bitmap), ("Texts", RecordType.EditText), ("Fonts", RecordType.Font) };
            Dictionary<int, string> instanceNames = GetInstanceNames(document);

            foreach (var (tab, type) in tabs)
                trees[tab] = document.Records.Where(record => record.Value.Type == type).OrderBy(record => record.Key).Select(record => CreateRecordNode(document, record.Key, instanceNames)).ToList();

            trees["Exports"] = document.Exports.GroupBy(export => export.CharacterId == IggyDocument.ROOT_TIMELINE ? IggyDocument.ROOT_TIMELINE_NAME : RecordInfo.GetTypeName(document.GetRecord(export.CharacterId)))
                .OrderBy(group => group.Key).Select(group =>
                {
                    var node = new TreeNode() { Header = $"{group.Key} ({group.Count()})", IsExpanded = true };
                    node.Children.AddRange(group.OrderBy(export => export.Name).Select(export => new TreeNode()
                    {
                        Header = $"{export.Name}  ({export.CharacterId})",
                        CharacterId = export.CharacterId,
                        IsRootTimeline = export.CharacterId == IggyDocument.ROOT_TIMELINE,
                        RenderThumbnail = export.CharacterId == IggyDocument.ROOT_TIMELINE ? null : GetThumbnailSource(document, export.CharacterId)
                    }));
                    return node;
                }).ToList();

            trees["Abc"] = document.Abc == abcTreeSource && Trees.ContainsKey("Abc") ? Trees["Abc"] : TreeNode.BuildCodeTree(document.Abc);
            abcTreeSource = document.Abc;
            trees["Textures"] = new List<TreeNode>();

            if (document.Textures != null)
                trees["Textures"].Add(CreateTextureNode(document, Path.GetFileName(document.TexturePath) ?? ".iggytex", document.Textures.Entries));

            if (document.TedTextures != null)
                trees["Textures"].Add(CreateTextureNode(document, Path.GetFileName(document.TedPath), document.TedTextures));

            return trees;
        }

        //The first instance name each record is placed with, for records without an export name
        private static Dictionary<int, string> GetInstanceNames(IggyDocument document)
        {
            var names = new Dictionary<int, string>();
            var timelines = document.Records.Values.OfType<IggySprite>().Select(sprite => sprite.Commands).Prepend(document.RootTimeline);

            foreach (IggyPlace place in timelines.SelectMany(commands => commands.OfType<IggyPlace>()).Where(place => place.CreatesObject && place.Name != null))
            {
                var placed = document.GetPlacedRecord(place);

                if (placed.HasValue && placed.Value.Document == document && !names.ContainsKey(placed.Value.CharacterId))
                    names[placed.Value.CharacterId] = place.Name;
            }

            return names;
        }

        private TreeNode CreateRecordNode(IggyDocument document, int characterId, Dictionary<int, string> instanceNames)
        {
            string header = GetRecordHeader(document, characterId);

            if (document.GetExportName(characterId) == null && instanceNames.TryGetValue(characterId, out string instance))
                header += $"  \"{instance}\"";

            var node = new TreeNode() { Header = header, CharacterId = characterId, RenderThumbnail = GetThumbnailSource(document, characterId) };

            switch (document.GetRecord(characterId))
            {
                case IggySprite sprite:
                    AddPlaceNodes(document, node, sprite.Commands);
                    break;
                case IggyEditText text:
                    string content = TextImage.GetText(text).Replace('\r', ' ').Replace('\n', ' ').Trim();
                    node.Detail = (content.Length > 0 ? $"\"{content}\"  " : "(no text)  ") + (text.FontClass ?? $"font {text.FontId}");
                    break;
                case IggyFont font:
                    node.Detail = $"{font.Name}, {font.GlyphCount} glyphs";
                    break;
            }

            return node;
        }

        private Func<System.Windows.Media.ImageSource> GetThumbnailSource(IggyDocument document, int characterId)
        {
            switch (document.GetRecord(characterId))
            {
                case IggyFont font:
                    return () => TextImage.DrawFontSample(font);
                case IggyEditText text:
                    return () => TextImage.DrawThumbnail(text);
                default:
                    return () => canvas.GetThumbnail(document, characterId);
            }
        }

        //One node for each place that creates an object, under the node of its timeline
        private static void AddPlaceNodes(IggyDocument document, TreeNode owner, List<IggyTimelineCommand> commands)
        {
            foreach (IggyPlace place in commands.OfType<IggyPlace>().Where(place => place.CreatesObject && place.Depth != 0))
            {
                var placed = document.GetPlacedRecord(place);
                string record = placed.HasValue ? $"{RecordInfo.GetTypeName(placed.Value.Document.GetRecord(placed.Value.CharacterId))} {placed.Value.CharacterId}" : place.ClassName;
                string name = place.Name != null ? $"  \"{place.Name}\"" : "";
                owner.Children.Add(new TreeNode() { Header = $"Depth {place.Depth}: {record}{name}", CharacterId = owner.CharacterId, IsRootTimeline = owner.IsRootTimeline, Place = place });
            }
        }

        private TreeNode CreateTextureNode(IggyDocument document, string file, List<IggyTextureEntry> entries)
        {
            var node = new TreeNode() { Header = $"{file} ({entries.Count})", IsExpanded = true };

            foreach (IggyTextureEntry texture in entries)
            {
                string export = document.GetExportName(texture.TextureId);
                node.Children.Add(new TreeNode()
                {
                    Header = export != null ? $"{texture.TextureId}  {export}" : texture.TextureId.ToString(),
                    Detail = RecordInfo.GetDdsSummary(texture.Data),
                    Texture = texture,
                    CharacterId = texture.TextureId,
                    RenderThumbnail = () => canvas.GetThumbnail(texture)
                });
            }

            return node;
        }

        private static IEnumerable<TreeNode> GetAllNodes(IEnumerable<TreeNode> nodes) => nodes.SelectMany(node => GetAllNodes(node.Children).Prepend(node));

        //A rebuilt tree keeps the open nodes of the old one, matched by their headers
        private static void KeepExpanded(List<TreeNode> oldNodes, List<TreeNode> newNodes)
        {
            if (oldNodes == newNodes)
                return;

            var oldByHeader = oldNodes.GroupBy(node => node.Header).ToDictionary(group => group.Key, group => group.First());

            foreach (TreeNode node in newNodes)
            {
                if (!oldByHeader.TryGetValue(node.Header, out TreeNode old))
                    continue;

                node.IsExpanded = old.IsExpanded;
                KeepExpanded(old.Children, node.Children);
            }
        }

        private static string GetRecordHeader(IggyDocument document, int characterId)
        {
            string export = document.GetExportName(characterId);
            return export != null ? $"{characterId}  {export}" : characterId.ToString();
        }

        //Rows show the header and the detail, so a tree is built again when either changed
        private static string GetNodeText(TreeNode node) => node.Header + "\n" + node.Detail;

        #endregion

        #region Selection
        private void Tree_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
        {
            if (!(e.NewValue is TreeNode node))
                return;

            //A press can start a drag onto the shown timeline, so a click shows the node on release
            if (treeDragStart.HasValue && Mouse.LeftButton == MouseButtonState.Pressed)
                pendingNode = node;
            else
                Select(node);
        }

        private void Tree_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            treeDragStart = null;

            if (pendingNode != null)
            {
                TreeNode node = pendingNode;
                pendingNode = null;
                Select(node);
            }
        }

        /// <param name="path">The breadcrumb of the timeline node shows, when it was opened from a parent timeline.</param>
        private void Select(TreeNode node, List<int> path = null)
        {
            //Group and ABC class nodes only show their properties. The canvas and the timeline stay as they are.
            if (!node.IsRootTimeline && node.Texture == null && !node.CharacterId.HasValue)
            {
                SelectObject(null);
                UpdateProperties(node.AbcClass);
                return;
            }

            timeline.StopPlaying();
            selectedNode = node;
            commands = null;

            if (node.IsRootTimeline)
            {
                timelineOwner = IggyDocument.ROOT_TIMELINE;
                commands = document.RootTimeline;
                canvas.ShowTimeline(commands, true);
            }
            else if (node.Texture != null)
            {
                canvas.ShowTexture(node.Texture);
            }
            else if (node.CharacterId.HasValue)
            {
                if (document.GetRecord(node.CharacterId.Value) is IggySprite sprite)
                {
                    timelineOwner = node.CharacterId.Value;
                    commands = sprite.Commands;
                    canvas.ShowTimeline(commands, false);
                }
                else
                {
                    canvas.ShowRecord(node.CharacterId.Value);
                }
            }

            timelinePath = commands == null ? new List<int>() : path ?? new List<int>() { timelineOwner };
            timeline.Crumbs = timelinePath.Select(GetTimelineName).ToList();
            CanvasStatus = GetCanvasStatus(node);
            BuildFrames();
            SelectObject(null);
            NotifyPropertyChanged(nameof(CanvasStatus));

            if (node.Place != null && commands != null)
            {
                Frame = commands.TakeWhile(command => command != node.Place).OfType<IggyShowFrame>().Count();
                SelectObject(layers.FirstOrDefault(layer => layer.Place == node.Place));
            }
        }

        //Group nodes show no properties. An ABC class node shows only its class. keepRecord is for frame changes: a record
        //is the same on every frame, so its views keep their controls during playback.
        private void UpdateProperties(string abcClass = null, bool keepRecord = false)
        {
            RecordViewModel oldRecord = RecordProperties;
            MovieProperties = null;
            TextureProperties = null;
            AbcClassProperties = null;
            PlacementProperties = null;
            RecordProperties = null;

            if (abcClass != null)
            {
                AbcClassProperties = new AbcClassViewModel(document, abcClass);
            }
            else if (document != null && selectedNode != null)
            {
                if (selectedObject != null)
                {
                    DisplayObject item = selectedObject;
                    IggyPlace place = item.Place;
                    PlacementProperties = new PlacementViewModel(document, timelineOwner, frame, item, canvas.HiddenPlaces.Contains(place), hidden => SetHidden(place, hidden));

                    if (keepRecord && oldRecord != null && oldRecord.Owner == item.Document && oldRecord.CharacterId == item.CharacterId)
                        RecordProperties = oldRecord;
                    else if (item.CharacterId.HasValue)
                        RecordProperties = new RecordViewModel(item.Document, item.CharacterId.Value, item.Document == document);
                }
                else if (selectedNode.IsRootTimeline)
                {
                    MovieProperties = new MovieViewModel(document);
                }
                else if (selectedNode.Texture != null)
                {
                    TextureProperties = new TextureViewModel(selectedNode.Texture);
                }
                else
                {
                    RecordProperties = new RecordViewModel(document, selectedNode.CharacterId.Value, true);
                }
            }

            NotifyPropertyChanged(nameof(MovieProperties));
            NotifyPropertyChanged(nameof(TextureProperties));
            NotifyPropertyChanged(nameof(AbcClassProperties));
            NotifyPropertyChanged(nameof(PlacementProperties));
            NotifyPropertyChanged(nameof(RecordProperties));
        }

        private void SetHidden(IggyPlace place, bool hidden)
        {
            if (hidden)
                canvas.HiddenPlaces.Add(place);
            else
                canvas.HiddenPlaces.Remove(place);

            RefreshLayers();
        }

        private string GetCanvasStatus(TreeNode node)
        {
            if (node.CharacterId.HasValue && node.Texture == null && document.GetRecord(node.CharacterId.Value) is IggyEditText)
                return "Stand-in font. The game uses its own.";

            return document.MissingImports.Count > 0 ? $"{IggyDocument.MISSING_IMPORT}: {string.Join(", ", document.MissingImports.Select(Path.GetFileName))}." : null;
        }

        private void BuildFrames(int? keepFrame = null)
        {
            frameCount = commands == null ? 0 : Math.Max(1, IggyTimeline.GetFrameCount(commands));
            frame = keepFrame.HasValue ? Math.Min(keepFrame.Value, Math.Max(0, frameCount - 1)) : commands != null ? Timeline.GetRestFrame(commands) : 0;
            canvas.Frame = frame;
            timeline.Show(document, timelineOwner, commands, frame);
            RefreshLayers();
        }

        private string GetTimelineName(int ownerId) => ownerId == IggyDocument.ROOT_TIMELINE ? IggyDocument.ROOT_TIMELINE_NAME : GetRecordHeader(document, ownerId);

        private void OpenTimeline(int ownerId, List<int> path)
        {
            TreeNode node = ownerId == IggyDocument.ROOT_TIMELINE ? RootNode : Trees["Sprites"].FirstOrDefault(item => item.CharacterId == ownerId);

            if (node != null)
                Select(node, path);
        }

        //A double-click on a timeline row opens the sprite it places, with a breadcrumb back to this timeline
        private void OpenSprite(IggyPlace place)
        {
            var placed = document.GetPlacedRecord(place);

            if (placed == null || !(placed.Value.Document.GetRecord(placed.Value.CharacterId) is IggySprite))
                return;

            if (placed.Value.Document != document)
            {
                MessagePrompt.Show($"The sprite is in the library {Path.GetFileName(placed.Value.Document.Path)}. Open that movie to see and edit its timeline.",
                    "Open sprite timeline", MessagePromptButtons.OK, MessagePromptIcon.Information);
                return;
            }

            OpenTimeline(placed.Value.CharacterId, timelinePath.Append(placed.Value.CharacterId).ToList());
        }

        private void RefreshLayers()
        {
            int? selectedDepth = selectedObject?.Depth;
            IggyPlace selectedPlace = selectedObject?.Place;
            layers = commands == null ? new List<DisplayObject>() : Timeline.GetDisplayList(document, commands, frame);

            //Keep the same object selected after a depth edit, and the same depth while the frame changes
            DisplayObject same = layers.FirstOrDefault(layer => layer.Place == selectedPlace) ?? layers.FirstOrDefault(layer => layer.Depth == selectedDepth);

            if (same != null || selectedObject != null)
                SelectObject(same);
        }

        #endregion

        private void Fit_Click(object sender, RoutedEventArgs e) => canvas.FitView();

        private void Exit_Click(object sender, RoutedEventArgs e) => Close();
    }
}
