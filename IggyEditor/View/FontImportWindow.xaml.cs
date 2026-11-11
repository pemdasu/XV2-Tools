using System.Windows;
using MahApps.Metro.Controls;
using Xv2CoreLib.Iggy;

namespace IggyEditor.View
{
    public partial class FontImportWindow : MetroWindow
    {
        public IggyFontImportOptions Options { get; private set; }

        public FontImportWindow(string ttfName, IggyFont font)
        {
            InitializeComponent();
            summaryText.Text = $"Replace the glyphs of \"{font.Name}\" ({font.GlyphCount} glyphs) with {ttfName}. The font name, the ID and the button and zeni bitmaps stay.";
        }

        private void Import_Click(object sender, RoutedEventArgs e)
        {
            Options = new IggyFontImportOptions()
            {
                AddNewCodes = allCodesRadio.IsChecked == true,
                Scale = scaleBox.Value ?? 1,
                WidthScale = widthScaleBox.Value ?? 1,
                KeepLineMetrics = keepMetricsCheck.IsChecked == true
            };
            DialogResult = true;
        }
    }
}
