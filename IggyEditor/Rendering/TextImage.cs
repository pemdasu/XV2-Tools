using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using IggyEditor.Model;
using Xv2CoreLib.Iggy;

namespace IggyEditor.Rendering
{
    /// <summary>
    /// Draws the initial text of an edit text record with WPF. The game draws it with its own installed fonts
    /// (sysfont01 and others), so this is only close: the font is a stand-in.
    /// </summary>
    public static class TextImage
    {
        public const int SCALE = 2;
        //Flash keeps a 2 pixel gutter inside a text field
        private const double GUTTER = 2;
        private const double TWIPS = 20;
        private static readonly Typeface StandInFont = new Typeface(new FontFamily("Arial"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

        private const string FONT_SAMPLE = "AaBbGgQq 0123 ?!%, あア漢字가";
        private const double FONT_SAMPLE_SIZE = 28;

        public static ImageSource DrawFontSample(IggyFont font)
        {
            var geometry = new StreamGeometry() { FillRule = FillRule.Nonzero };
            double pen = 0;

            using (StreamGeometryContext context = geometry.Open())
            {
                foreach (char code in FONT_SAMPLE)
                {
                    int index = font.Codes.BinarySearch(code);

                    if (index < 0)
                        continue;

                    foreach (IggyVertex vertex in font.Glyphs[index].SubShapes.SelectMany(sub => sub.Vertices))
                    {
                        var point = new Point((pen + vertex.X) * FONT_SAMPLE_SIZE, vertex.Y * FONT_SAMPLE_SIZE);

                        switch (vertex.Type)
                        {
                            case IggyVertexType.MoveTo:
                                context.BeginFigure(point, true, true);
                                break;
                            case IggyVertexType.LineTo:
                                context.LineTo(point, false, false);
                                break;
                            case IggyVertexType.CurveTo:
                                context.QuadraticBezierTo(new Point((pen + vertex.ControlX) * FONT_SAMPLE_SIZE, vertex.ControlY * FONT_SAMPLE_SIZE), point, false, false);
                                break;
                        }
                    }

                    pen += font.Advances[index];
                }
            }

            if (geometry.IsEmpty())
                return null;

            geometry.Freeze();
            var image = new DrawingImage(new GeometryDrawing(Brushes.White, null, geometry));
            image.Freeze();
            return image;
        }

        /// <summary>The rendered text cropped to its drawn pixels, so a short text in a wide field still fills a list thumbnail.</summary>
        public static ImageSource DrawThumbnail(IggyEditText text)
        {
            var rendered = Render(text);

            if (!rendered.HasValue)
                return null;

            var (width, height, rgba, _) = rendered.Value;
            int left = width, top = height, right = -1, bottom = -1;

            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    if (rgba[(y * width + x) * 4 + 3] == 0)
                        continue;

                    left = Math.Min(left, x);
                    right = Math.Max(right, x);
                    top = Math.Min(top, y);
                    bottom = Math.Max(bottom, y);
                }
            }

            if (right < 0)
                return null;

            int cropWidth = right - left + 1, cropHeight = bottom - top + 1;
            var bgra = new byte[cropWidth * cropHeight * 4];

            for (int y = 0; y < cropHeight; y++)
            {
                for (int x = 0; x < cropWidth; x++)
                {
                    int from = ((top + y) * width + left + x) * 4, to = (y * cropWidth + x) * 4;
                    bgra[to] = rgba[from + 2];
                    bgra[to + 1] = rgba[from + 1];
                    bgra[to + 2] = rgba[from];
                    bgra[to + 3] = rgba[from + 3];
                }
            }

            var bitmap = BitmapSource.Create(cropWidth, cropHeight, 96, 96, PixelFormats.Bgra32, null, bgra, cropWidth * 4);
            bitmap.Freeze();
            return bitmap;
        }

        /// <summary>A piece of text with the HTML formatting around it. Null values keep the record's own color and size.</summary>
        private class Run
        {
            public string Text;
            public Color? Color;
            public double? Size;
            public bool Italic, Underline, Image;
        }

        public static string GetText(IggyEditText text) => string.Concat(GetRuns(text).Select(run => run.Text)).TrimEnd('\n');

        //Flash HTML: font color and size, i, u, br, p and img. Other tags (b, textformat, span, a, li) keep their text. The stand-in font is always bold.
        private static List<Run> GetRuns(IggyEditText text)
        {
            if (string.IsNullOrEmpty(text.Text) || !text.Flags.HasFlag(IggyEditTextFlags.Html))
                return new List<Run>() { new Run() { Text = text.Text ?? "" } };

            var runs = new List<Run>();
            var fonts = new Stack<(Color? Color, double? Size)>();
            (Color? Color, double? Size) font = (null, null);
            int italic = 0, underline = 0;

            foreach (Match part in Regex.Matches(text.Text, @"<(/?)(\w+)([^>]*)>|[^<]+"))
            {
                string tag = part.Groups[2].Value.ToLowerInvariant();
                bool closing = part.Groups[1].Value == "/";

                switch (tag)
                {
                    case "":
                        runs.Add(new Run() { Text = WebUtility.HtmlDecode(part.Value), Color = font.Color, Size = font.Size, Italic = italic > 0, Underline = underline > 0 });
                        break;
                    case "font" when closing:
                        font = fonts.Count > 0 ? fonts.Pop() : (null, null);
                        break;
                    case "font":
                        fonts.Push(font);
                        string color = GetAttribute(part.Groups[3].Value, "color");
                        string size = GetAttribute(part.Groups[3].Value, "size");
                        font = (TryParseColor(color) ?? font.Color, double.TryParse(size, NumberStyles.Float, CultureInfo.InvariantCulture, out double pixels) ? pixels : font.Size);
                        break;
                    case "i":
                        italic += closing ? -1 : 1;
                        break;
                    case "u":
                        underline += closing ? -1 : 1;
                        break;
                    case "br":
                    case "p" when closing:
                        runs.Add(new Run() { Text = "\n" });
                        break;
                    //The game draws the image the src names, from a library export. The canvas shows the name.
                    case "img" when !closing:
                        runs.Add(new Run() { Text = $"[{GetAttribute(part.Groups[3].Value, "src")}]", Size = font.Size, Image = true });
                        break;
                }
            }

            return runs;
        }

        private static string GetAttribute(string attributes, string name)
        {
            Match match = Regex.Match(attributes, $@"\b{name}\s*=\s*(""([^""]*)""|'([^']*)')", RegexOptions.IgnoreCase);
            return match.Success ? match.Groups[2].Value + match.Groups[3].Value : null;
        }

        private static Color? TryParseColor(string color)
        {
            if (color == null || !Regex.IsMatch(color, "^#[0-9A-Fa-f]{6}$"))
                return null;

            uint rgb = Convert.ToUInt32(color.Substring(1), 16);
            return Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        }

        /// <summary>
        /// RGBA pixels with straight alpha, SCALE pixels per stage pixel, and the stage rectangle to draw them in. That is the
        /// record bounds, or bigger for an auto size text whose text does not fit. Null when there is nothing to draw.
        /// </summary>
        public static (int Width, int Height, byte[] Rgba, IggyRect Bounds)? Render(IggyEditText text)
        {
            List<Run> runs = GetRuns(text);
            string content = string.Concat(runs.Select(run => run.Text)).TrimEnd('\n');
            IggyRect bounds = text.Bounds;

            if (content.Trim().Length == 0 || bounds.XMax - bounds.XMin < 1 || bounds.YMax - bounds.YMin < 1)
                return null;

            Color color = RecordInfo.ToColor(text.ColorRgba);
            var align = (IggyTextAlign)text.Align;
            double left = GUTTER + text.LeftMargin / TWIPS + text.Indent / TWIPS;
            double right = GUTTER + text.RightMargin / TWIPS;
            double fontSize = Math.Max(1, text.FontHeight / TWIPS);
            bool wordWrap = text.Flags.HasFlag(IggyEditTextFlags.WordWrap);

            //Trimming is off: WPF draws "..." by default when a word is wider than MaxTextWidth
            var formatted = new FormattedText(content, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, StandInFont, fontSize, new SolidColorBrush(color), 1.0)
            {
                Trimming = TextTrimming.None,
                TextAlignment = align switch { IggyTextAlign.Right => TextAlignment.Right, IggyTextAlign.Center => TextAlignment.Center, IggyTextAlign.Justify => TextAlignment.Justify, _ => TextAlignment.Left }
            };

            if (wordWrap)
                formatted.MaxTextWidth = Math.Max(1, bounds.XMax - bounds.XMin - left - right);

            int start = 0;

            foreach (Run run in runs.Where(run => run.Text.Length > 0))
            {
                int count = Math.Min(run.Text.Length, content.Length - start);

                if (count <= 0)
                    break;

                if (run.Image)
                    formatted.SetForegroundBrush(Brushes.Gray, start, count);
                else if (run.Color.HasValue)
                    formatted.SetForegroundBrush(new SolidColorBrush(Color.FromArgb(color.A, run.Color.Value.R, run.Color.Value.G, run.Color.Value.B)), start, count);

                if (run.Size.HasValue)
                    formatted.SetFontSize(Math.Max(1, run.Size.Value), start, count);

                if (run.Italic)
                    formatted.SetFontStyle(FontStyles.Italic, start, count);

                if (run.Underline)
                    formatted.SetTextDecorations(TextDecorations.Underline, start, count);

                start += run.Text.Length;
            }

            //Flash grows an auto size field to fit its text. Left aligned text grows right, centered grows both ways, right aligned grows left.
            if (text.Flags.HasFlag(IggyEditTextFlags.AutoSize))
            {
                double neededWidth = (wordWrap ? 0 : formatted.WidthIncludingTrailingWhitespace) + left + right;
                double extra = Math.Max(0, neededWidth - (bounds.XMax - bounds.XMin));
                double grow = align switch { IggyTextAlign.Right => 1, IggyTextAlign.Center => 0.5, _ => 0 };
                bounds.XMin -= (float)(extra * grow);
                bounds.XMax += (float)(extra * (1 - grow));
                bounds.YMax = Math.Max(bounds.YMax, bounds.YMin + (float)(formatted.Height + 2 * GUTTER));

                if (!wordWrap)
                    formatted.MaxTextWidth = Math.Max(1, bounds.XMax - bounds.XMin - left - right);
            }
            else if (!wordWrap)
            {
                //A single line field without word wrap keeps every line whole and clips it at the field edge
                formatted.MaxTextWidth = Math.Max(formatted.WidthIncludingTrailingWhitespace, bounds.XMax - bounds.XMin - left - right);
            }

            double width = bounds.XMax - bounds.XMin;
            double height = bounds.YMax - bounds.YMin;
            var visual = new DrawingVisual();

            using (DrawingContext context = visual.RenderOpen())
            {
                context.PushClip(new RectangleGeometry(new Rect(0, 0, width * SCALE, height * SCALE)));
                context.PushTransform(new ScaleTransform(SCALE, SCALE));
                context.DrawText(formatted, new Point(left, GUTTER));
            }

            int pixelWidth = (int)Math.Ceiling(width * SCALE);
            int pixelHeight = (int)Math.Ceiling(height * SCALE);
            var bitmap = new RenderTargetBitmap(pixelWidth, pixelHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);

            byte[] pixels = new byte[pixelWidth * pixelHeight * 4];
            bitmap.CopyPixels(pixels, pixelWidth * 4, 0);

            //Premultiplied BGRA to straight RGBA
            for (int i = 0; i < pixels.Length; i += 4)
            {
                byte alpha = pixels[i + 3];
                byte blue = pixels[i];

                if (alpha == 0)
                    continue;

                pixels[i] = (byte)Math.Min(255, pixels[i + 2] * 255 / alpha);
                pixels[i + 1] = (byte)Math.Min(255, pixels[i + 1] * 255 / alpha);
                pixels[i + 2] = (byte)Math.Min(255, blue * 255 / alpha);
            }

            return (pixelWidth, pixelHeight, pixels, bounds);
        }
    }
}
