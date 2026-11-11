using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Windows;
using LB_Common.Forms;
using LB_Common.Mvvm;
using Microsoft.Win32;
using IggyEditor.Model;
using Xv2CoreLib;
using Xv2CoreLib.Resource.App;
using Xv2CoreLib.Resource.UndoRedo;

namespace IggyEditor.View
{
    /// <summary>The IggyEditor settings, in the shared LB tools settings file. It is saved when the window closes.</summary>
    public partial class SettingsWindow : AutoObservableWindow
    {
        private static Settings Settings => SettingsManager.Instance.Settings;

        public string[] Languages => Xenoverse2.LanguageSuffixNoExt;
        public int MaxUndoLimit => UndoManager.MaximumMaxCapacity;

        public string DefaultLanguage
        {
            get => Settings.IggyEditor_DefaultLanguage;
            set => Settings.IggyEditor_DefaultLanguage = value;
        }

        public double? UndoLimit
        {
            get => Settings.UndoLimit;
            set
            {
                if (!value.HasValue)
                    return;

                Settings.UndoLimit = (int)value.Value;
                UndoManager.Instance.SetCapacity(Settings.UndoLimit);
            }
        }

        public string GameDirectory => Settings.GameDirectory;
        public string Xv1Directory => Settings.IggyEditor_Xv1Directory;
        public string MxmlcText => string.IsNullOrEmpty(Settings.IggyEditor_MxmlcPath) ? $"From PATH: {CodeView.MxmlcPath ?? "not found"}" : Settings.IggyEditor_MxmlcPath;

        public SettingsWindow(Window owner)
        {
            InitializeComponent();
            Owner = owner;
            DataContext = this;
        }

        /// <summary>Ask for DBXV.exe and keep its folder when it is a Xenoverse 1 folder.</summary>
        public static bool PickXv1Folder(Window owner)
        {
            var dialog = new OpenFileDialog() { Filter = "Xenoverse 1 (DBXV.exe)|DBXV.exe", Title = "Select DBXV.exe in the Xenoverse 1 folder" };

            if (dialog.ShowDialog(owner) != true)
                return false;

            if (!MovieSource.IsXv1Directory(Path.GetDirectoryName(dialog.FileName)))
            {
                MessagePrompt.Show("The folder has no data.cpk next to DBXV.exe.", "Xenoverse 1 folder", MessagePromptButtons.OK, MessagePromptIcon.Error);
                return false;
            }

            Settings.IggyEditor_Xv1Directory = Path.GetDirectoryName(dialog.FileName);
            SettingsManager.Instance.SaveSettings();
            return true;
        }

        private void BrowseGame_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog() { Filter = "Xenoverse 2 (DBXV2.exe)|DBXV2.exe", Title = "Select DBXV2.exe in the bin folder of DB Xenoverse 2" };

            if (dialog.ShowDialog(this) != true)
                return;

            string folder = Path.GetDirectoryName(Path.GetDirectoryName(dialog.FileName));

            if (!SettingsManager.IsGameDirValid(folder))
            {
                MessagePrompt.Show("Select DBXV2.exe in the bin folder of the game. The game directory is the folder above bin.", "Xenoverse 2 folder", MessagePromptButtons.OK, MessagePromptIcon.Error);
                return;
            }

            Settings.GameDirectory = folder;
            NotifyPropertyChanged(nameof(GameDirectory));
        }

        private void BrowseXv1_Click(object sender, RoutedEventArgs e)
        {
            if (PickXv1Folder(this))
                NotifyPropertyChanged(nameof(Xv1Directory));
        }

        private void BrowseMxmlc_Click(object sender, RoutedEventArgs e)
        {
            if (CodeView.PickMxmlc(this))
                NotifyPropertyChanged(nameof(MxmlcText));
        }

        private void ClearMxmlc_Click(object sender, RoutedEventArgs e)
        {
            CodeView.SetMxmlc("");
            NotifyPropertyChanged(nameof(MxmlcText));
        }

        private void Window_Closing(object sender, CancelEventArgs e) => SettingsManager.Instance.SaveSettings();
    }
}
