using CommunityToolkit.Mvvm.ComponentModel;

namespace IggyEditor.Preview
{
    /// <summary>One line of the log, as in XenoKit's log: a repeated message raises Num instead of adding a row.</summary>
    public class LogEntry : ObservableObject
    {
        private int num = 1;

        public LogKind Type { get; }
        public string Message { get; }
        //Code file ("package/Class.as" or "ABC") and 1-based line of a compile error. Null for other entries.
        public string File { get; }
        public int Line { get; }
        public string Location => File == null ? "" : Line > 0 ? $"{File}:{Line}" : File;

        public int Num
        {
            get => num;
            set => SetProperty(ref num, value);
        }

        public LogEntry(LogKind type, string message, string file, int line)
        {
            Type = type;
            Message = message;
            File = file;
            Line = line;
        }
    }

    /// <summary>Log kinds, with the same values as LogKind in iggyPreviewHost.cpp.</summary>
    public enum LogKind
    {
        Info = 0,
        Warning = 1,
        Trace = 2,
        Callback = 3,
        Error = 4
    }
}
