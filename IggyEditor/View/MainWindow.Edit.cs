using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit.Editing;
using IggyEditor.Model;
using IggyEditor.Preview;
using IggyEditor.Rendering;
using IggyEditor.ViewModel;
using LB_Common.Forms;
using Microsoft.Win32;
using Xv2CoreLib.Iggy;
using Xv2CoreLib.IggyTexture;

namespace IggyEditor.View
{
    public partial class MainWindow
    {
        #region Save
        private const string KEEP_NAME_MESSAGE = "The game finds a movie and its texture files by name, so keep the file name and pick another folder.";

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            if (document == null)
                return;

            //A movie from the game data is never written back there
            if (document.Source.FromGame)
                SaveAs_Click(sender, e);
            else
                Save(document.Path);
        }

        private void SaveAs_Click(object sender, RoutedEventArgs e)
        {
            if (document == null)
                return;

            var dialog = new SaveFileDialog() { Filter = MOVIE_FILTER, Title = "Save Iggy movie", FileName = Path.GetFileName(document.Path) };

            if (dialog.ShowDialog(this) == true)
            {
                if (!string.Equals(Path.GetFileName(dialog.FileName), Path.GetFileName(document.Path), StringComparison.OrdinalIgnoreCase))
                {
                    MessagePrompt.Show(KEEP_NAME_MESSAGE, "Save as", MessagePromptButtons.OK, MessagePromptIcon.Warning);
                    return;
                }

                Save(dialog.FileName);
            }
        }

        /// <summary>
        /// Saves a copy for the other game, with the texture files, and opens it. XV1 movies are 32-bit, XV2 movies 64-bit.
        /// The movie format is the same, but the games open other libraries, answer other ExternalInterface calls and map fonts
        /// differently, so the user sees that list first.
        /// </summary>
        private void Convert_Click(object sender, RoutedEventArgs e)
        {
            if (document == null)
                return;

            var game = (Xv2CoreLib.BCS.Version)((FrameworkElement)sender).Tag;
            string gameName = IggyGameSupport.GetGameName(game);
            List<string> problems;

            try
            {
                problems = document.FindProblems(game);
            }
            catch (Exception ex)
            {
                MessagePrompt.Show("Could not check the movie.", "Convert", MessagePromptButtons.OK, MessagePromptIcon.Error, ex.Message);
                return;
            }

            if (problems.Count > 0 && MessagePrompt.Show($"The movie uses {problems.Count} things that {gameName} does not provide (details below). Convert anyway?", "Convert",
                MessagePromptButtons.YesNo, MessagePromptIcon.Warning, string.Join(Environment.NewLine, problems.Select(problem => "- " + problem))) != MessagePromptResult.Yes)
                return;

            var dialog = new SaveFileDialog() { Filter = MOVIE_FILTER, Title = $"Save the {gameName} copy", FileName = Path.GetFileName(document.Path) };

            if (dialog.ShowDialog(this) != true)
                return;

            if (!string.Equals(Path.GetFileName(dialog.FileName), Path.GetFileName(document.Path), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(Path.GetFullPath(dialog.FileName), document.Source.FromGame ? null : Path.GetFullPath(document.Path), StringComparison.OrdinalIgnoreCase))
            {
                MessagePrompt.Show(KEEP_NAME_MESSAGE, "Convert", MessagePromptButtons.OK, MessagePromptIcon.Warning);
                return;
            }

            try
            {
                document.Save(dialog.FileName, Xv2CoreLib.Iggy.IggyLayout.FromGame(game));
            }
            catch (Exception ex)
            {
                MessagePrompt.Show($"Could not convert to {dialog.FileName}.", "Convert failed", MessagePromptButtons.OK, MessagePromptIcon.Error, ex.Message);
                return;
            }

            Load(dialog.FileName, MovieSource.Disk);
            LogView.Add(LogKind.Info, $"Converted to {gameName}: {dialog.FileName}" + (problems.Count > 0 ? $" ({problems.Count} warnings)" : ""));
        }

        private void Save(string path)
        {
            try
            {
                document.Save(path);
            }
            catch (Exception ex)
            {
                MessagePrompt.Show($"Could not save {path}.", "Save failed", MessagePromptButtons.OK, MessagePromptIcon.Error, ex.Message);
                return;
            }

            if (codeView.HasUnappliedEdits)
                LogView.Add(LogKind.Warning, "Saved without the code edits that are not applied. Apply them in the code panel and save again.");

            NotifyPropertyChanged(nameof(WindowTitle));
            UpdateProperties();
            UpdateGamePreview();
        }
        #endregion

        #region Edit
        //Edits come from bindings and the undo system, so the views are rebuilt once after them
        private void QueueRefresh()
        {
            if (refreshQueued || document == null)
                return;

            refreshQueued = true;
            //A direct RefreshAfterEdit in between clears the flag, so the queued one is skipped
            Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (refreshQueued)
                    RefreshAfterEdit();
            }));
        }

        private void RefreshAfterEdit()
        {
            refreshQueued = false;
            canvas.Invalidate();

            if (showGamePreview)
                gamePreview.Reload();
            int newTextureKey = GetTextureKey();

            if (newTextureKey != textureKey)
            {
                textureKey = newTextureKey;
                canvas.ClearTextures();
            }

            Dictionary<string, List<TreeNode>> trees = BuildTrees(document);
            NotifyPropertyChanged(nameof(WindowTitle));

            if (!trees.Keys.All(key => Trees.ContainsKey(key) && (trees[key] == Trees[key] || GetAllNodes(trees[key]).Select(GetNodeText).SequenceEqual(GetAllNodes(Trees[key]).Select(GetNodeText)))))
            {
                SetTrees(trees);

                //Keep what is shown, without moving the view
                TreeNode old = selectedNode;
                selectedNode = old == null ? null : GetAllNodes(trees.Values.SelectMany(tree => tree)).FirstOrDefault(node =>
                    node.IsRootTimeline == old.IsRootTimeline && node.CharacterId == old.CharacterId && (node.Texture == null) == (old.Texture == null) && node.Place == null);
            }
            else
            {
                foreach (TreeNode node in GetAllNodes(Trees.Values.SelectMany(tree => tree)))
                    node.ResetThumbnail();
            }

            //Undo can remove the record whose timeline or properties are shown
            if (selectedNode == null || (selectedNode.IsRecord && document.GetRecord(selectedNode.CharacterId.Value) == null) ||
                (commands != null && timelineOwner != IggyDocument.ROOT_TIMELINE && !(document.GetRecord(timelineOwner) is IggySprite)))
            {
                Select(RootNode);
                return;
            }

            BuildFrames(frame);
            UpdateProperties();
        }

        //Changes when a texture entry is added, removed or gets other data, so the canvas reloads its textures only then
        private int GetTextureKey()
        {
            var entries = (document.Textures?.Entries ?? new List<IggyTextureEntry>()).Concat(document.Ted?.Entries ?? new List<IggyTextureEntry>());
            return entries.Aggregate(17, (key, entry) => key * 31 + entry.TextureId * 7 + (entry.Data != null ? RuntimeHelpers.GetHashCode(entry.Data) : 0));
        }

        private void Run(string title, Action edit)
        {
            if (document != null)
                PropertyViewModel.RunEdit(title, edit);
        }

        private int? NewRecordTimeline => commands != null ? timelineOwner : (int?)null;

        private void SelectNewest()
        {
            //The new place has the highest depth, see Edits.AddPlacement
            RefreshAfterEdit();
            SelectObject(layers.OrderByDescending(layer => layer.Depth).FirstOrDefault());
        }

        private void NewClip_Click(object sender, RoutedEventArgs e)
        {
            Run("New clip", () =>
            {
                var position = document.GetNewPosition(timelineOwner);
                Edits.NewSprite(document, NewRecordTimeline, frame, position.X, position.Y);
                SelectNewest();
            });
        }

        private void NewEditText_Click(object sender, RoutedEventArgs e)
        {
            Run("New edit text", () =>
            {
                var position = document.GetNewPosition(timelineOwner);
                Edits.NewEditText(document, NewRecordTimeline, frame, position.X, position.Y);
                SelectNewest();
            });
        }

        private void AddBitmap_Click(object sender, RoutedEventArgs e)
        {
            byte[] dds = PickTexture("Add bitmap");

            if (dds == null)
                return;

            Run("Add bitmap", () =>
            {
                var position = document.GetNewPosition(timelineOwner);
                Edits.AddBitmap(document, dds, NewRecordTimeline, frame, position.X, position.Y);
                SelectNewest();
            });
        }

        private void ReplaceBitmap_Click(object sender, RoutedEventArgs e)
        {
            int? bitmapId = selectedObject != null ? selectedObject.CharacterId : selectedNode?.Texture == null ? selectedNode?.CharacterId : null;

            if (document == null || !bitmapId.HasValue || !(document.GetRecord(bitmapId.Value) is IggyBitmap) || (selectedObject != null && selectedObject.Document != document))
            {
                MessagePrompt.Show("Select a bitmap of this movie in the tree or on the canvas first.", "Replace bitmap texture", MessagePromptButtons.OK, MessagePromptIcon.Information);
                return;
            }

            byte[] dds = PickTexture("Replace bitmap texture");

            if (dds != null)
                Run("Replace bitmap texture", () => Edits.ReplaceBitmap(document, bitmapId.Value, dds));
        }

        private IggyFont GetSelectedFont(string title)
        {
            if (document != null && selectedObject == null && selectedNode?.Texture == null && selectedNode?.CharacterId is int id && document.GetRecord(id) is IggyFont font)
                return font;

            MessagePrompt.Show("Select a font record in the tree first. The game fonts are in the font libraries, for example data/system/iggy/sysfont01_ab.iggy.",
                title, MessagePromptButtons.OK, MessagePromptIcon.Information);
            return null;
        }

        private void ExportFont_Click(object sender, RoutedEventArgs e)
        {
            IggyFont font = GetSelectedFont("Export font as TTF");

            if (font == null)
                return;

            var dialog = new SaveFileDialog() { Filter = FONT_FILTER, Title = "Export font as TTF", FileName = Path.GetFileNameWithoutExtension(document.Path) + ".ttf" };

            if (dialog.ShowDialog(this) != true)
                return;

            try
            {
                File.WriteAllBytes(dialog.FileName, IggyFontTtf.Export(font));
                LogView.Add(LogKind.Info, $"Exported \"{font.Name}\" ({font.GlyphCount} glyphs) to {dialog.FileName}.");
            }
            catch (Exception ex)
            {
                MessagePrompt.Show($"Could not export the font to {dialog.FileName}.", "Export font as TTF", MessagePromptButtons.OK, MessagePromptIcon.Error, ex.Message);
            }
        }

        private void ImportFont_Click(object sender, RoutedEventArgs e)
        {
            const string title = "Import TTF into font";
            IggyFont font = GetSelectedFont(title);

            if (font == null)
                return;

            var fileDialog = new OpenFileDialog() { Filter = FONT_FILTER, Title = title };

            if (fileDialog.ShowDialog(this) != true)
                return;

            var optionsWindow = new FontImportWindow(Path.GetFileName(fileDialog.FileName), font) { Owner = this };

            if (optionsWindow.ShowDialog() != true)
                return;

            IggyFontImport import;

            try
            {
                import = IggyFontTtf.Import(font, fileDialog.FileName, optionsWindow.Options);
            }
            catch (Exception ex)
            {
                MessagePrompt.Show($"Could not read {fileDialog.FileName}.", title, MessagePromptButtons.OK, MessagePromptIcon.Error, ex.Message);
                return;
            }

            Run(title, () => Edits.ImportFont(document, font, import));

            foreach (string line in import.Log)
                LogView.Add(LogKind.Info, line);

            string missing = import.MissingCodes.Count > 0 ? $" {import.MissingCodes.Count} codes are not in the TTF and keep their old glyph (listed in the log)." : "";
            MessagePrompt.Show($"{import.ReplacedCount} glyphs replaced, {import.AddedCount} added, {import.Kerning.Count} kerning pairs.{missing}",
                title, MessagePromptButtons.OK, MessagePromptIcon.Information);
        }

        /// <summary>The DDS of a DDS or PNG file, see Edits.ReadAsDds. Null when cancelled.</summary>
        private byte[] PickTexture(string title)
        {
            var dialog = new OpenFileDialog() { Filter = TEXTURE_FILTER, Title = title };

            if (dialog.ShowDialog(this) != true)
                return null;

            try
            {
                return Edits.ReadAsDds(dialog.FileName);
            }
            catch (Exception ex)
            {
                MessagePrompt.Show($"Could not read {dialog.FileName}.", title, MessagePromptButtons.OK, MessagePromptIcon.Error, ex.Message);
                return null;
            }
        }

        //A selected placement comes first, else the record node selected in the tree
        private int? SelectedRecordId => selectedObject == null && selectedNode != null && selectedNode.IsRecord ? selectedNode.CharacterId : null;

        private void Copy_Click(object sender, RoutedEventArgs e)
        {
            if (selectedObject != null || SelectedRecordId.HasValue)
                clipboard = (object)selectedObject ?? SelectedRecordId.Value;
        }

        private void Paste_Click(object sender, RoutedEventArgs e) => Duplicate(clipboard);

        private void Duplicate_Click(object sender, RoutedEventArgs e) => Duplicate((object)selectedObject ?? SelectedRecordId);

        //A placement goes onto the shown timeline at the shown frame, a record gets a free ID
        private void Duplicate(object item)
        {
            switch (item)
            {
                case DisplayObject placement when commands != null:
                    Run("Duplicate placement", () =>
                    {
                        Edits.CopyPlacement(document, timelineOwner, frame, placement);
                        SelectNewest();
                    });
                    break;
                case int characterId:
                    Run("Duplicate record", () => Edits.DuplicateRecord(document, characterId));
                    break;
            }
        }

        private void Delete_Click(object sender, RoutedEventArgs e)
        {
            if (selectedObject != null)
                Run("Delete placement", () => Edits.RemovePlacement(document, timelineOwner, selectedObject));
            else if (SelectedRecordId is int characterId)
                Run("Delete record", () => Edits.DeleteRecord(document, characterId));
        }

        private void Rename_Click(object sender, RoutedEventArgs e)
        {
            if (selectedObject == null)
                return;

            DisplayObject item = selectedObject;
            string name = StringInput.Show("Rename", "Instance name", item.Name ?? "", null, "AS3 finds the object by this name. Empty removes it.");

            if (name != null && name != (item.Name ?? ""))
                Run("Rename", () => Edits.SetName(document, timelineOwner, item, name));
        }

        private void ShowCode_Click(object sender, RoutedEventArgs e)
        {
            if (selectedNode?.AbcClass == null)
                return;

            ShowCode = true;
            codeView.ShowMember(selectedNode.AbcClass, selectedNode.AbcMember);
        }

        //The menu is a shared resource, so its items are found by Tag instead of by name
        private void ItemMenu_Opened(object sender, RoutedEventArgs e)
        {
            var menu = (ContextMenu)sender;
            bool canvasMenu = menu.PlacementTarget == canvas;
            bool hasTarget = document != null && (selectedObject != null || (!canvasMenu && SelectedRecordId.HasValue));
            bool canPaste = clipboard is int || (clipboard != null && commands != null);
            bool timelineNode = !canvasMenu && selectedObject == null && selectedNode != null &&
                (selectedNode.IsRootTimeline || (selectedNode.IsRecord && document.GetRecord(selectedNode.CharacterId.Value) is IggySprite));

            foreach (FrameworkElement item in menu.Items.OfType<FrameworkElement>())
            {
                switch (item.Tag as string)
                {
                    case "Target":
                        item.IsEnabled = hasTarget;
                        break;
                    case "Paste":
                        item.IsEnabled = canPaste;
                        break;
                    case "Rename":
                        item.IsEnabled = selectedObject != null && selectedObject.Document == document;
                        break;
                    case "AddChild":
                        item.Visibility = timelineNode ? Visibility.Visible : Visibility.Collapsed;
                        break;
                    case "Code":
                        item.Visibility = !canvasMenu && selectedNode?.AbcClass != null ? Visibility.Visible : Visibility.Collapsed;
                        break;
                }
            }
        }

        //A WPF tree does not select on a right click, so the context menu would act on the old selection
        private void Tree_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            DependencyObject element = e.OriginalSource as DependencyObject;

            while (element != null && !(element is TreeViewItem))
                element = VisualTreeHelper.GetParent(element);

            if (element is TreeViewItem item)
            {
                item.IsSelected = true;
                item.Focus();
            }
        }

        private void InsertFrame_Click(object sender, RoutedEventArgs e) => timeline.InsertFrame();

        private void RemoveFrame_Click(object sender, RoutedEventArgs e) => timeline.RemoveFrame();

        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            //These keys edit the text in a text box, number box or the code panel
            if (document == null || e.OriginalSource is TextBoxBase || e.OriginalSource is TextArea)
                return;

            bool control = Keyboard.Modifiers == ModifierKeys.Control;

            switch (e.Key)
            {
                case Key.Delete when Keyboard.Modifiers == ModifierKeys.None:
                    Delete_Click(sender, e);
                    break;
                case Key.C when control:
                    Copy_Click(sender, e);
                    break;
                case Key.V when control:
                    Paste_Click(sender, e);
                    break;
                case Key.D when control:
                    Duplicate_Click(sender, e);
                    break;
                default:
                    return;
            }

            e.Handled = true;
        }

        private void Canvas_PlaceClicked(IggyPlace place)
        {
            canvas.Focus();
            SelectObject(place != null ? layers.FirstOrDefault(layer => layer.Place == place) : null);
        }

        private void Canvas_TransformFinished(IggyMatrix matrix)
        {
            if (selectedObject != null)
            {
                Run("Transform", () => Edits.SetMatrix(document, timelineOwner, selectedObject, matrix));
                RefreshAfterEdit();
            }
        }

        private void Canvas_RecordDropped(int characterId, Microsoft.Xna.Framework.Vector2 point)
        {
            Run("Place record", () =>
            {
                Edits.AddPlacement(document, timelineOwner, frame, characterId, point.X, point.Y);
                SelectNewest();
            });
        }

        private void Tree_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            treeDragNode = (e.OriginalSource as FrameworkElement)?.DataContext as TreeNode;
            treeDragStart = e.GetPosition(this);
        }

        //Records of this movie can be dragged onto the canvas
        private void Tree_PreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed || !treeDragStart.HasValue || treeDragNode == null)
                return;

            Vector moved = e.GetPosition(this) - treeDragStart.Value;

            if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;

            TreeNode node = treeDragNode;
            treeDragStart = null;
            pendingNode = null;

            if (node.Texture != null || !node.CharacterId.HasValue || node.IsRootTimeline || document.GetRecord(node.CharacterId.Value) is IggyFont or null)
                return;

            DragDrop.DoDragDrop((DependencyObject)sender, new DataObject(IggyCanvas.RECORD_DRAG_FORMAT, node.CharacterId.Value), DragDropEffects.Copy);
        }
        #endregion
    }
}
