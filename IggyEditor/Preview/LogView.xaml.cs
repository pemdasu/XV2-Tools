using System;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace IggyEditor.Preview
{
    /// <summary>
    /// The editor log: Iggy warnings, AS3 trace and game callbacks from the game preview, and code compile errors.
    /// Every LogView shows the same entries.
    /// </summary>
    public partial class LogView : UserControl
    {
        private const int MaxLogEntries = 2000;
        private static readonly ObservableCollection<LogEntry> entries = new ObservableCollection<LogEntry>();

        public static event Action<LogEntry> LineOpened;

        public LogView()
        {
            InitializeComponent();
            logGrid.ItemsSource = entries;
        }

        public static void Add(LogKind type, string message, string file = null, int line = 0)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                if (entries[i].Type != type || entries[i].Message != message || entries[i].File != file || entries[i].Line != line)
                    continue;

                entries[i].Num++;

                //A message repeated every frame is already on top, so it does not move
                if (i != 0)
                    entries.Move(i, 0);

                return;
            }

            entries.Insert(0, new LogEntry(type, message, file, line));

            if (entries.Count > MaxLogEntries)
                entries.RemoveAt(entries.Count - 1);
        }

        private void LogGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (logGrid.SelectedItem is LogEntry entry && entry.File != null)
                LineOpened?.Invoke(entry);
        }

        private void CopyLogEntry_Click(object sender, RoutedEventArgs e)
        {
            if (logGrid.SelectedItem is LogEntry entry)
                Clipboard.SetText($"Severity: {entry.Type}{Environment.NewLine}Occurrences: {entry.Num}{Environment.NewLine}Location: {entry.Location}{Environment.NewLine}Message: {entry.Message}");
        }

        private void ClearLog_Click(object sender, RoutedEventArgs e) => entries.Clear();
    }
}
