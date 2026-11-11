using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using IggyEditor.Model;
using Xv2CoreLib.Iggy;

namespace IggyEditor.Preview
{
    public partial class GamePreviewView : UserControl
    {
        //What the game calls before these menus show anything. Other movies start with an empty list.
        private static readonly Dictionary<string, string> DefaultStartupCalls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["OPTION"] = "Initialize(1)\nStart()",
            ["POPUP_PAUSE"] = "SetUserData(0, 6)\nSetUserData(1, \"Resume\")\nSetUserData(2, \"Command List\")\nSetUserData(3, \"Options\")\n" +
                              "SetUserData(4, \"Help\")\nSetUserData(5, \"Retry\")\nSetUserData(6, \"Quit\")\nSetUserData(7, 1)\nSetUserData(8, 1)\n" +
                              "SetUserData(9, 1)\nSetUserData(10, 1)\nSetUserData(11, 1)\nSetUserData(12, 1)\nSetUserData(13, 1)\nSetUserData(14, 0)"
        };

        private readonly WriteableBitmap bitmap = new WriteableBitmap(GamePreview.Width, GamePreview.Height, 96, 96, PixelFormats.Bgr32, null);
        private IggyDocument document;
        private GamePad gamePad;

        public GamePreviewView()
        {
            InitializeComponent();
            frameImage.Source = bitmap;
        }

        /// <summary>
        /// Opens the movie in the preview, with the libraries and textures of the document's language. The startup calls reset
        /// to the defaults when the movie changes. The preview runs iggy_w64.dll, so it shows only 64-bit (XV2) movies.
        /// </summary>
        public void Open(IggyDocument movie)
        {
            if (movie.Path != document?.Path)
                callsBox.Text = DefaultStartupCalls.TryGetValue(Path.GetFileNameWithoutExtension(movie.Path), out string calls) ? calls.Replace("\n", Environment.NewLine) : "";

            document = movie;
            Restart();
        }

        /// <summary>Opens the document again, so the preview shows the edits made since it opened.</summary>
        public void Reload()
        {
            if (document != null)
                Restart();
        }

        public void Stop()
        {
            CompositionTarget.Rendering -= OnRendering;
            GamePreview.Close();
        }

        private void Restart()
        {
            Stop();

            frameImage.Visibility = Visibility.Visible;

            if (document == null)
                return;

            if (document.Movie.Layout == IggyLayout.Bits32)
            {
                frameImage.Visibility = Visibility.Collapsed;
                statusText.Text = "The game preview shows only 64-bit (Xenoverse 2) movies.";
                return;
            }

            gamePad = new GamePad();

            try
            {
                GamePreview.Start(GamePreview.FindIggyDll(document.Path, document.Source));
                GamePreview.Open(document);
                DrawFrame();
                GamePreview.RunCalls(callsBox.Text);
                statusText.Text = "";
            }
            catch (Exception ex)
            {
                LogView.Add(LogKind.Error, ex.Message);
                statusText.Text = ex.Message;
                return;
            }

            CompositionTarget.Rendering += OnRendering;
            frameHost.Focus();
        }

        private void OnRendering(object sender, EventArgs e)
        {
            //The pad drives the movie only while the picture has focus, the same as the keyboard
            if (frameHost.IsKeyboardFocused)
                gamePad.Poll();

            DrawFrame();
        }

        private void DrawFrame()
        {
            bitmap.Lock();

            if (GamePreview.DrawFrame(bitmap.BackBuffer))
                bitmap.AddDirtyRect(new Int32Rect(0, 0, GamePreview.Width, GamePreview.Height));

            bitmap.Unlock();
        }

        //Only game keys go to the movie, as their Windows virtual-key codes (the Flash key codes the game sends).
        //Other keys (Tab, Alt and menu keys) stay with WPF.
        private void FrameHost_Key(object sender, KeyEventArgs e)
        {
            int code = KeyInterop.VirtualKeyFromKey(e.Key);

            if (!StateClipSpec.IsGameKey(code))
                return;

            GamePreview.SendKey(code, e.IsDown);
            e.Handled = true;
        }

        private void FrameHost_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => GamePreview.ReleaseKeys();

        private void FrameHost_MouseDown(object sender, MouseButtonEventArgs e) => frameHost.Focus();

        private void Restart_Click(object sender, RoutedEventArgs e) => Restart();

        private void RunCalls_Click(object sender, RoutedEventArgs e) => GamePreview.RunCalls(callsBox.Text);
    }
}
