using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using IggyEditor.Model;
using Xv2CoreLib.ABC;
using Xv2CoreLib.Iggy;
using Xv2CoreLib.Resource.App;

namespace IggyEditor.Preview
{
    /// <summary>
    /// Runs a movie in the game's own Iggy runtime through iggyPreviewHost.dll. The game's iggy_w64.dll is loaded
    /// from the user's game folder. It is never copied or shipped with the editor.
    /// </summary>
    public static class GamePreview
    {
        public const int Width = 1920;
        public const int Height = 1080;

        private const string HostDll = "iggyPreviewHost.dll";

        private static bool started;
        //Kept in a field so the GC does not collect the delegate while native code holds it
        private static LogCallback logCallback;
        //Game keys the movie has been sent as down, from the keyboard and the pad together
        private static readonly HashSet<int> downKeys = new HashSet<int>();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void LogCallback(int kind, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr LoadLibraryEx(string path, IntPtr file, uint flags);

        private const uint LOAD_WITH_ALTERED_SEARCH_PATH = 0x8;

        [DllImport(HostDll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int Preview_Start(int width, int height, LogCallback log);

        [DllImport(HostDll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int Preview_AddLibrary([MarshalAs(UnmanagedType.LPUTF8Str)] string url, byte[] iggy, int iggySize, byte[] tex, int texSize, byte[] ted, int tedSize);

        [DllImport(HostDll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int Preview_OpenMovie(byte[] iggy, int iggySize, byte[] tex, int texSize, byte[] ted, int tedSize);

        [DllImport(HostDll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int Preview_Frame(IntPtr pixels);

        [DllImport(HostDll, CallingConvention = CallingConvention.Cdecl)]
        private static extern void Preview_CloseMovie();

        [DllImport(HostDll, CallingConvention = CallingConvention.Cdecl)]
        private static extern int Preview_Call([MarshalAs(UnmanagedType.LPUTF8Str)] string name, int count, int[] types, double[] numbers,
            [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] strings);

        [DllImport(HostDll, CallingConvention = CallingConvention.Cdecl)]
        private static extern void Preview_Key(int code, int down);

        //Same values as CallArgumentType in iggyPreviewHost.cpp
        private enum CallArgumentType
        {
            Number = 0,
            Boolean = 1,
            String = 2
        }

        private static readonly Regex CallPattern = new Regex(@"^\s*([A-Za-z_][A-Za-z0-9_]*)\s*\((.*)\)\s*$");
        private static readonly Regex ArgumentPattern = new Regex(@"\s*(""[^""]*""|[^,]+)\s*(,|$)");

        /// <summary>
        /// Finds bin\iggy_w64.dll in the game folder from the settings, or in a folder above a movie on disk
        /// (a game install or a CPK extract).
        /// </summary>
        public static string FindIggyDll(string moviePath, MovieSource source)
        {
            var folders = new List<string> { SettingsManager.Instance.Settings.GameDirectory };

            if (!source.FromGame)
            {
                for (DirectoryInfo folder = new FileInfo(moviePath).Directory; folder != null; folder = folder.Parent)
                    folders.Add(folder.FullName);
            }

            return folders.Where(folder => !string.IsNullOrEmpty(folder)).Select(folder => Path.Combine(folder, "bin", "iggy_w64.dll")).FirstOrDefault(File.Exists);
        }

        /// <summary>
        /// Loads the game's iggy_w64.dll and the host, then starts Iggy. Only the first call does work. Iggy warnings, AS3 trace
        /// and game callbacks go to the log.
        /// </summary>
        public static void Start(string iggyDllPath)
        {
            if (started)
                return;

            if (iggyDllPath == null || !File.Exists(iggyDllPath))
                throw new FileNotFoundException("Game preview needs the game's bin\\iggy_w64.dll. Set the game folder in the settings, or open a movie from inside the game folder.");

            //The host imports iggy_w64.dll by name, so loading the game copy first makes Windows bind the host to it
            if (LoadLibraryEx(iggyDllPath, IntPtr.Zero, LOAD_WITH_ALTERED_SEARCH_PATH) == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"Could not load {iggyDllPath}");

            string hostPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, HostDll);

            if (LoadLibraryEx(hostPath, IntPtr.Zero, LOAD_WITH_ALTERED_SEARCH_PATH) == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"Could not load {hostPath}. Build it with Preview\\Native\\build.cmd.");

            logCallback = (kind, text) => LogView.Add((LogKind)kind, text);

            if (Preview_Start(Width, Height, logCallback) == 0)
                throw new InvalidOperationException("The Iggy preview could not start. See the log.");

            started = true;
        }

        /// <summary>
        /// Opens the movie from the editor's document, with its edits, and the libraries the document loaded, deepest imports
        /// first. Each library brings the texture files the document picked for it.
        /// </summary>
        public static void Open(IggyDocument document)
        {
            Close();

            var (edited, tex, ted) = document.GetEditedBytes();
            byte[] iggy = Parser.DecryptFontLibrary(edited);

            AddLibraries(document, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            LogView.Add(LogKind.Info, $"Opening {document.Source.Describe(document.Path)} with the unsaved edits");

            if (Preview_OpenMovie(iggy, iggy.Length, tex, tex?.Length ?? 0, ted, ted?.Length ?? 0) == 0)
                throw new InvalidOperationException("Iggy could not create the movie. See the log.");

            var movie = new IggyMovie(IggyFile.Load(iggy));
            byte[] abc = movie.GetAbc();
            List<string> gameCalls = abc != null ? Abc.GetCallbackNames(abc) : new List<string>();

            //Libraries keep their exported bitmaps and fonts (sysfont adds one empty edit text) on the main timeline.
            //Iggy draws none of these there, so such a movie shows nothing by itself.
            var notDrawn = new HashSet<int>(new[] { RecordType.Bitmap, RecordType.Font, RecordType.EditText }.SelectMany(movie.GetRecordsOfType));
            bool drawsNothing = movie.ReadRootTimeline().OfType<IggyPlace>().All(place => place.Character.HasValue && notDrawn.Contains(place.Character.Value));

            if (drawsNothing)
                LogView.Add(LogKind.Info, "This movie places nothing it can draw on its main timeline. It is a library of shared symbols " +
                    "or fonts that other movies import, so the preview stays empty.");
            else if (gameCalls.Count > 0)
                LogView.Add(LogKind.Info, $"The game drives this movie through {string.Join(", ", gameCalls)}. " +
                    "If nothing shows, add the calls the game makes to Startup calls.");
        }

        //Iggy finds a library by the path the movie imports it with
        private static void AddLibraries(IggyDocument document, HashSet<string> loadedUrls)
        {
            foreach (string missing in document.MissingImports)
                LogView.Add(LogKind.Warning, $"Imported library {missing}: {IggyDocument.MISSING_IMPORT}");

            foreach (var (importPath, library) in document.Libraries)
            {
                if (!loadedUrls.Add(importPath))
                    continue;

                AddLibraries(library, loadedUrls);

                byte[] iggy = Parser.DecryptFontLibrary(library.Source.Read(library.Path));
                var (tex, ted) = library.GetTextureBytes();
                Preview_AddLibrary(importPath, iggy, iggy.Length, tex, tex?.Length ?? 0, ted, ted?.Length ?? 0);
            }
        }

        /// <summary>
        /// Runs AS3 callbacks the way the game drives a menu, one per line, for example <c>Initialize(1)</c> then <c>Start()</c>.
        /// Arguments are numbers, true or false, or "strings".
        /// </summary>
        public static void RunCalls(string calls)
        {
            if (!started)
                return;

            foreach (string line in calls.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                Match call = CallPattern.Match(line);

                if (!call.Success)
                {
                    LogView.Add(LogKind.Error, $"Cannot read the call \"{line.Trim()}\". Write it as Name(arg, arg).");
                    continue;
                }

                var types = new List<int>();
                var numbers = new List<double>();
                var strings = new List<string>();
                bool valid = true;

                foreach (Match argument in ArgumentPattern.Matches(call.Groups[2].Value))
                {
                    string text = argument.Groups[1].Value.Trim();

                    if (text.Length == 0)
                        continue;

                    if (!TryReadArgument(text, out CallArgumentType type, out double number, out string stringValue))
                    {
                        LogView.Add(LogKind.Error, $"Argument {text} in \"{line.Trim()}\" is not a number, true, false or a \"string\".");
                        valid = false;
                        break;
                    }

                    types.Add((int)type);
                    numbers.Add(number);
                    strings.Add(stringValue);
                }

                if (valid)
                    Preview_Call(call.Groups[1].Value, types.Count, types.ToArray(), numbers.ToArray(), strings.ToArray());
            }
        }

        private static bool TryReadArgument(string text, out CallArgumentType type, out double number, out string stringValue)
        {
            number = 0;
            stringValue = "";

            switch (text)
            {
                case "true":
                case "false":
                    type = CallArgumentType.Boolean;
                    number = text == "true" ? 1 : 0;
                    return true;
                case var _ when text.StartsWith("\""):
                    type = CallArgumentType.String;
                    stringValue = text.Trim('"');
                    return true;
                default:
                    type = CallArgumentType.Number;
                    return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number);
            }
        }

        /// <summary>
        /// Sends a key press or release to the movie when it changes the key state. code is a Windows virtual-key code,
        /// which Flash uses as its key code.
        /// </summary>
        public static void SendKey(int code, bool down)
        {
            if (started && (down ? downKeys.Add(code) : downKeys.Remove(code)))
                Preview_Key(code, down ? 1 : 0);
        }

        public static void ReleaseKeys()
        {
            if (started)
            {
                foreach (int code in downKeys)
                    Preview_Key(code, 0);
            }

            downKeys.Clear();
        }

        /// <summary>
        /// Ticks the movie to real time and writes one BGRA frame (Width * 4 bytes per row) to pixels. False when the
        /// picture did not change, so pixels were not written.
        /// </summary>
        public static bool DrawFrame(IntPtr pixels)
        {
            return started && Preview_Frame(pixels) != 0;
        }

        public static void Close()
        {
            downKeys.Clear();

            if (started)
                Preview_CloseMovie();
        }
    }
}
