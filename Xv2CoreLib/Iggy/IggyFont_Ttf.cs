using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Media;
using Xv2CoreLib.Resource;

namespace Xv2CoreLib.Iggy
{
    public class IggyFontImportOptions
    {
        public bool AddNewCodes { get; set; }
        public double Scale { get; set; } = 1;
        public double WidthScale { get; set; } = 1;
        public bool KeepLineMetrics { get; set; } = true;
    }

    public class IggyFontImport
    {
        public List<IggyGlyph> Glyphs { get; set; }
        public List<ushort> Codes { get; set; }
        public List<float> Advances { get; set; }
        public List<IggyKerning> Kerning { get; set; }
        public ushort Ascent { get; set; }
        public ushort Descent { get; set; }
        public ushort Leading { get; set; }
        public IggyRect Bounds { get; set; }

        public int ReplacedCount { get; set; }
        public int AddedCount { get; set; }
        public List<ushort> MissingCodes { get; set; } = new List<ushort>();
        public List<string> Log { get; set; } = new List<string>();
    }

    public static class IggyFontTtf
    {
        public const int UNITS_PER_EM = 2048;
        public const double SWF_EM = 20480;
        private const double CURVE_TOLERANCE_EM = 0.0005;
        private const int MAX_CURVE_SPLITS = 8;

        private struct Point
        {
            public double X, Y;
            public bool OnCurve;
        }

        #region Export
        public static byte[] Export(IggyFont font)
        {
            if (font.Glyphs.Count != font.Codes.Count || font.Glyphs.Count != font.Advances.Count)
                throw new InvalidDataException("IggyFont: Glyphs, Codes and Advances must have the same count.");

            var ttf = new TrueTypeFont()
            {
                FamilyName = string.IsNullOrEmpty(font.Name) ? "IggyFont" : font.Name,
                UnitsPerEm = UNITS_PER_EM,
                Ascender = ToTtfMetric(font.Ascent),
                Descender = -ToTtfMetric(font.Descent),
                LineGap = ToTtfMetric(font.Leading),
                CodePages = GetCodePages(font.LanguageCode)
            };

            ttf.Glyphs.Add(new TrueTypeGlyph() { Advance = UNITS_PER_EM / 2 });

            for (int i = 0; i < font.Glyphs.Count; i++)
            {
                var glyph = new TrueTypeGlyph() { Advance = (int)Math.Round(font.Advances[i] * UNITS_PER_EM) };

                foreach (List<Point> contour in GetContours(font.Glyphs[i]))
                    glyph.Contours.Add(contour.Select(point => new TrueTypePoint() { X = ToUnits(point.X), Y = -ToUnits(point.Y), OnCurve = point.OnCurve }).ToList());

                ttf.Glyphs.Add(glyph);
                ttf.CharacterMap[font.Codes[i]] = i + 1;
            }

            foreach (IggyKerning pair in font.Kerning)
            {
                //Pairs for codes the font has no glyph for cannot be written by glyph index
                if (ttf.CharacterMap.TryGetValue(pair.Code1, out int left) && ttf.CharacterMap.TryGetValue(pair.Code2, out int right))
                    ttf.Kerning.Add((left, right, (short)Math.Round(pair.Adjustment * UNITS_PER_EM / SWF_EM)));
            }

            return ttf.Save();
        }

        private static int ToUnits(double em) => (int)Math.Round(em * UNITS_PER_EM);

        private static int ToTtfMetric(ushort swfUnits) => (int)Math.Round(swfUnits * UNITS_PER_EM / SWF_EM);

        private static uint GetCodePages(byte languageCode)
        {
            const uint LATIN1 = 1;

            switch (languageCode)
            {
                case 2: return LATIN1 | 1u << 17;
                case 3: return LATIN1 | 1u << 19;
                case 4: return LATIN1 | 1u << 18;
                case 5: return LATIN1 | 1u << 20;
                default: return LATIN1;
            }
        }

        private static List<List<Point>> GetContours(IggyGlyph glyph)
        {
            var contours = new List<List<Point>>();

            foreach (IggyVertex vertex in glyph.SubShapes.SelectMany(sub => sub.Vertices))
            {
                switch (vertex.Type)
                {
                    case IggyVertexType.MoveTo:
                        contours.Add(new List<Point>() { new Point() { X = vertex.X, Y = vertex.Y, OnCurve = true } });
                        break;
                    case IggyVertexType.LineTo:
                    case IggyVertexType.CurveTo:
                        if (contours.Count == 0)
                            throw new InvalidDataException("IggyFont: a glyph outline starts without a move.");

                        if (vertex.Type == IggyVertexType.CurveTo)
                            contours[contours.Count - 1].Add(new Point() { X = vertex.ControlX, Y = vertex.ControlY });

                        contours[contours.Count - 1].Add(new Point() { X = vertex.X, Y = vertex.Y, OnCurve = true });
                        break;
                    default:
                        throw new InvalidDataException($"IggyFont: unknown glyph vertex type {(byte)vertex.Type}.");
                }
            }

            foreach (List<Point> contour in contours)
            {
                Point first = contour[0], last = contour[contour.Count - 1];

                if (contour.Count > 1 && last.X == first.X && last.Y == first.Y)
                    contour.RemoveAt(contour.Count - 1);
            }

            return contours.Where(contour => contour.Count > 1).ToList();
        }
        #endregion

        #region Import
        public static IggyFontImport Import(IggyFont font, string path, IggyFontImportOptions options)
        {
            if (options.Scale <= 0 || options.WidthScale <= 0)
                throw new ArgumentException("The scale and the width scale must be above 0.");

            //WPF caches the font list of a folder the first time it loads a font from it, so a font saved there later fails
            //to load (NullReferenceException in FontFaceLayoutInfo). Each import loads a copy from its own folder.
            string folder = Path.Combine(Path.GetTempPath(), "IggyFontImport", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);

            try
            {
                string copy = Path.Combine(folder, Path.GetFileName(path));
                File.Copy(path, copy);
                return Import(font, new GlyphTypeface(new Uri(copy)), Path.GetFileName(path), options);
            }
            finally
            {
                DeleteImportFolder(folder);
            }
        }

        //WPF can keep the copy open until the typeface is collected. Then the folder stays in %TEMP%, which is harmless.
        private static void DeleteImportFolder(string folder)
        {
            try
            {
                Directory.Delete(folder, true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        private static IggyFontImport Import(IggyFont font, GlyphTypeface typeface, string fileName, IggyFontImportOptions options)
        {
            byte[] fontData;

            using (Stream stream = typeface.GetFontStream())
            using (var memory = new MemoryStream())
            {
                stream.CopyTo(memory);
                fontData = memory.ToArray();
            }

            Dictionary<string, int> tables = ReadTableDirectory(fontData);
            int head = GetTable(tables, "head"), hhea = GetTable(tables, "hhea");
            int unitsPerEm = BigEndianConverter.ReadUInt16(fontData, head + 18);
            double scaleX = options.Scale * options.WidthScale, scaleY = options.Scale;

            IDictionary<int, ushort> characterMap = typeface.CharacterToGlyphMap;
            var oldGlyphs = new Dictionary<ushort, int>();

            for (int i = 0; i < font.Codes.Count; i++)
                oldGlyphs[font.Codes[i]] = i;

            var codes = new SortedSet<ushort>(font.Codes);
            int skipped = 0;

            if (options.AddNewCodes)
            {
                foreach (int code in characterMap.Keys)
                {
                    //Iggy codes are UCS-2
                    if (code < 0xFFFF)
                        codes.Add((ushort)code);
                    else
                        skipped++;
                }
            }

            var result = new IggyFontImport()
            {
                Glyphs = new List<IggyGlyph>(),
                Codes = codes.ToList(),
                Advances = new List<float>(),
                Ascent = font.Ascent,
                Descent = font.Descent,
                Leading = font.Leading
            };

            IggyGlyph template = font.Glyphs.FirstOrDefault(glyph => glyph.SubShapes.Count > 0);
            var importedCodes = new HashSet<ushort>();

            foreach (ushort code in result.Codes)
            {
                bool hasOld = oldGlyphs.TryGetValue(code, out int old);

                if (!characterMap.TryGetValue(code, out ushort glyphIndex))
                {
                    result.Glyphs.Add(font.Glyphs[old]);
                    result.Advances.Add(font.Advances[old]);
                    result.MissingCodes.Add(code);
                    continue;
                }

                //Read at the TTF em size, so the points are in font units
                Geometry outline = typeface.GetGlyphOutline(glyphIndex, unitsPerEm, unitsPerEm);
                var contours = GetContours(outline, CURVE_TOLERANCE_EM * unitsPerEm).Select(contour => contour.Select(point => new Point()
                {
                    //WPF flips y, so a 0 comes back as -0. Adding 0 makes it +0, as in the game files.
                    X = point.X * scaleX / unitsPerEm + 0.0,
                    Y = point.Y * scaleY / unitsPerEm + 0.0,
                    OnCurve = point.OnCurve
                }).ToList()).ToList();

                result.Glyphs.Add(CreateGlyph(contours, hasOld ? font.Glyphs[old] : template));
                result.Advances.Add((float)(typeface.AdvanceWidths[glyphIndex] * scaleX));
                importedCodes.Add(code);

                if (hasOld)
                    result.ReplacedCount++;
                else
                    result.AddedCount++;
            }

            if (!options.KeepLineMetrics)
            {
                result.Ascent = ToSwfMetric(BigEndianConverter.ReadInt16(fontData, hhea + 4), unitsPerEm, scaleY);
                result.Descent = ToSwfMetric(-BigEndianConverter.ReadInt16(fontData, hhea + 6), unitsPerEm, scaleY);
                result.Leading = ToSwfMetric(BigEndianConverter.ReadInt16(fontData, hhea + 8), unitsPerEm, scaleY);
            }

            result.Kerning = GetKerning(font, fontData, tables, characterMap, importedCodes, unitsPerEm, scaleX, result.Log);
            result.Bounds = GetBounds(result.Glyphs, font.Bounds);

            result.Log.Add($"Imported {fileName}: {result.ReplacedCount} glyphs replaced, {result.AddedCount} added, {result.Kerning.Count} kerning pairs.");

            if (skipped > 0)
                result.Log.Add($"{skipped} codes above U+FFFF were skipped: Iggy font codes are 16 bits.");

            if (result.MissingCodes.Count > 0)
                result.Log.Add($"{result.MissingCodes.Count} codes are not in the TTF and keep their old glyph: " + string.Join(" ", result.MissingCodes.Select(code => $"U+{code:X4}")));

            return result;
        }

        private static ushort ToSwfMetric(int units, int unitsPerEm, double scale) => (ushort)Math.Max(0, Math.Min(ushort.MaxValue, Math.Round(units * scale * SWF_EM / unitsPerEm)));

        private static List<IggyKerning> GetKerning(IggyFont font, byte[] data, Dictionary<string, int> tables, IDictionary<int, ushort> characterMap,
            HashSet<ushort> importedCodes, int unitsPerEm, double scale, List<string> log)
        {
            var pairs = new Dictionary<(ushort, ushort), short>();

            //The TTF only has kerning between its own glyphs, so other pairs (also those that name a code without a glyph) stay
            foreach (IggyKerning pair in font.Kerning.Where(pair => !importedCodes.Contains(pair.Code1) || !importedCodes.Contains(pair.Code2)))
                pairs[(pair.Code1, pair.Code2)] = pair.Adjustment;

            if (!tables.TryGetValue("kern", out int kern))
            {
                log.Add(tables.ContainsKey("GPOS") ? "The TTF keeps its kerning in GPOS, which is not read. The imported glyphs have no kerning." : "The TTF has no kerning.");
                return SortKerning(pairs);
            }

            var codesOfGlyph = characterMap.Where(map => map.Key < 0xFFFF && importedCodes.Contains((ushort)map.Key)).GroupBy(map => map.Value)
                .ToDictionary(group => group.Key, group => group.Select(map => (ushort)map.Key).ToList());

            int count = BigEndianConverter.ReadUInt16(data, kern + 2);
            int at = kern + 4;

            for (int table = 0; table < count; table++)
            {
                int length = BigEndianConverter.ReadUInt16(data, at + 2);
                ushort coverage = BigEndianConverter.ReadUInt16(data, at + 4);

                //Format 0, horizontal, not cross-stream
                if (coverage >> 8 == 0 && (coverage & 0x5) == 0x1)
                {
                    int pairCount = BigEndianConverter.ReadUInt16(data, at + 6);

                    for (int i = 0; i < pairCount; i++)
                    {
                        int pair = at + TrueTypeFont.KERN_SUBTABLE_HEADER + TrueTypeFont.KERN_PAIR_SIZE * i;
                        ushort left = BigEndianConverter.ReadUInt16(data, pair), right = BigEndianConverter.ReadUInt16(data, pair + 2);
                        double value = BigEndianConverter.ReadInt16(data, pair + 4) * scale * SWF_EM / unitsPerEm;

                        if (!codesOfGlyph.TryGetValue(left, out var leftCodes) || !codesOfGlyph.TryGetValue(right, out var rightCodes) || Math.Round(value) == 0)
                            continue;

                        foreach (ushort code1 in leftCodes)
                            foreach (ushort code2 in rightCodes)
                                pairs[(code1, code2)] = (short)Math.Max(short.MinValue, Math.Min(short.MaxValue, Math.Round(value)));
                    }
                }

                at += length;
            }

            return SortKerning(pairs);
        }

        private static List<IggyKerning> SortKerning(Dictionary<(ushort Code1, ushort Code2), short> pairs)
        {
            return pairs.OrderBy(pair => pair.Key.Code1).ThenBy(pair => pair.Key.Code2)
                .Select(pair => new IggyKerning() { Code1 = pair.Key.Code1, Code2 = pair.Key.Code2, Adjustment = pair.Value }).ToList();
        }

        private static Dictionary<string, int> ReadTableDirectory(byte[] data)
        {
            int start = 0;

            if (data.Length >= 16 && BigEndianConverter.ReadUInt32(data, 0) == 0x74746366)
                start = (int)BigEndianConverter.ReadUInt32(data, 12);

            int count = BigEndianConverter.ReadUInt16(data, start + 4);
            var tables = new Dictionary<string, int>();

            for (int i = 0; i < count; i++)
            {
                int record = start + TrueTypeFont.TABLE_DIRECTORY_HEADER + TrueTypeFont.TABLE_RECORD_SIZE * i;
                string tag = Encoding.ASCII.GetString(data, record, 4);
                int offset = (int)BigEndianConverter.ReadUInt32(data, record + 8), length = (int)BigEndianConverter.ReadUInt32(data, record + 12);

                if (offset < 0 || length < 0 || offset + length > data.Length)
                    throw new InvalidDataException($"The font table {tag} is outside the file.");

                tables[tag] = offset;
            }

            return tables;
        }

        private static int GetTable(Dictionary<string, int> tables, string tag)
        {
            return tables.TryGetValue(tag, out int offset) ? offset : throw new InvalidDataException($"The font has no {tag} table.");
        }

        private static List<List<Point>> GetContours(Geometry outline, double tolerance)
        {
            var contours = new List<List<Point>>();

            foreach (PathFigure figure in PathGeometry.CreateFromGeometry(outline).Figures)
            {
                var contour = new List<Point>() { OnCurve(figure.StartPoint) };
                System.Windows.Point current = figure.StartPoint;

                foreach (PathSegment segment in figure.Segments)
                {
                    switch (segment)
                    {
                        case LineSegment line:
                            contour.Add(OnCurve(current = line.Point));
                            break;
                        case PolyLineSegment lines:
                            foreach (System.Windows.Point point in lines.Points)
                                contour.Add(OnCurve(current = point));
                            break;
                        case QuadraticBezierSegment quadratic:
                            contour.Add(OffCurve(quadratic.Point1));
                            contour.Add(OnCurve(current = quadratic.Point2));
                            break;
                        case PolyQuadraticBezierSegment quadratics:
                            for (int i = 0; i + 1 < quadratics.Points.Count; i += 2)
                            {
                                contour.Add(OffCurve(quadratics.Points[i]));
                                contour.Add(OnCurve(current = quadratics.Points[i + 1]));
                            }
                            break;
                        case BezierSegment cubic:
                            AddCubic(contour, current, cubic.Point1, cubic.Point2, cubic.Point3, tolerance, 0);
                            current = cubic.Point3;
                            break;
                        case PolyBezierSegment cubics:
                            for (int i = 0; i + 2 < cubics.Points.Count; i += 3)
                            {
                                AddCubic(contour, current, cubics.Points[i], cubics.Points[i + 1], cubics.Points[i + 2], tolerance, 0);
                                current = cubics.Points[i + 2];
                            }
                            break;
                        default:
                            throw new InvalidDataException($"Glyph outlines with {segment.GetType().Name} are not supported.");
                    }
                }

                Point first = contour[0], last = contour[contour.Count - 1];

                if (contour.Count > 1 && last.OnCurve && last.X == first.X && last.Y == first.Y)
                    contour.RemoveAt(contour.Count - 1);

                if (contour.Count > 1)
                    contours.Add(contour);
            }

            return contours;
        }

        private static void AddCubic(List<Point> contour, System.Windows.Point start, System.Windows.Point control1, System.Windows.Point control2, System.Windows.Point end,
            double tolerance, int depth)
        {
            //WPF returns TrueType quadratics as cubics. Take the quadratic control back from the first cubic control and
            //snap it to the font unit grid it came from, so TrueType outlines read back exactly.
            var fromStart = (System.Windows.Point)((3 * (Vector)control1 - (Vector)start) / 2);
            var fromEnd = (System.Windows.Point)((3 * (Vector)control2 - (Vector)end) / 2);

            if ((fromStart - fromEnd).Length < 0.001)
            {
                contour.Add(OffCurve(SnapToUnits(fromStart)));
                contour.Add(OnCurve(end));
                return;
            }

            //One quadratic through the cubic's end points. The error is at most sqrt(3)/36 * |end - 3 control2 + 3 control1 - start|.
            Vector third = (Vector)end - 3 * (Vector)control2 + 3 * (Vector)control1 - (Vector)start;
            double error = Math.Sqrt(3) / 36 * third.Length;

            if (error <= tolerance || depth >= MAX_CURVE_SPLITS)
            {
                var control = (System.Windows.Point)((3 * ((Vector)control1 + (Vector)control2) - (Vector)start - (Vector)end) / 4);
                contour.Add(OffCurve(control));
                contour.Add(OnCurve(end));
                return;
            }

            System.Windows.Point a = Mid(start, control1), b = Mid(control1, control2), c = Mid(control2, end);
            System.Windows.Point ab = Mid(a, b), bc = Mid(b, c), middle = Mid(ab, bc);
            AddCubic(contour, start, a, ab, middle, tolerance, depth + 1);
            AddCubic(contour, middle, bc, c, end, tolerance, depth + 1);
        }

        private static System.Windows.Point SnapToUnits(System.Windows.Point point)
        {
            double Snap(double value) => Math.Abs(value - Math.Round(value)) < 0.001 ? Math.Round(value) : value;
            return new System.Windows.Point(Snap(point.X), Snap(point.Y));
        }

        private static System.Windows.Point Mid(System.Windows.Point a, System.Windows.Point b) => new System.Windows.Point((a.X + b.X) / 2, (a.Y + b.Y) / 2);

        private static Point OnCurve(System.Windows.Point point) => new Point() { X = point.X, Y = point.Y, OnCurve = true };

        private static Point OffCurve(System.Windows.Point point) => new Point() { X = point.X, Y = point.Y };

        //The winding stays as in the TTF: vanilla sysfont01_ab_cyex winds its outer contours the other way and draws fine
        private static IggyGlyph CreateGlyph(List<List<Point>> contours, IggyGlyph template)
        {
            var vertices = new List<IggyVertex>();

            foreach (List<Point> contour in contours)
            {
                vertices.Add(new IggyVertex() { Type = IggyVertexType.MoveTo, X = (float)contour[0].X, Y = (float)contour[0].Y, Fill1 = (ushort)(vertices.Count == 0 ? 0 : 1) });

                for (int i = 1; i <= contour.Count; i++)
                {
                    Point point = contour[i % contour.Count];

                    if (point.OnCurve)
                    {
                        vertices.Add(new IggyVertex() { Type = IggyVertexType.LineTo, X = (float)point.X, Y = (float)point.Y, Fill1 = 1 });
                        continue;
                    }

                    //Two off-curve points in a row have an implied on-curve point between them
                    Point next = contour[(i + 1) % contour.Count];
                    Point end = next.OnCurve ? next : new Point() { X = (point.X + next.X) / 2, Y = (point.Y + next.Y) / 2, OnCurve = true };
                    vertices.Add(new IggyVertex() { Type = IggyVertexType.CurveTo, X = (float)end.X, Y = (float)end.Y, ControlX = (float)point.X, ControlY = (float)point.Y, Fill1 = 1 });

                    if (next.OnCurve)
                        i++;
                }
            }

            var glyph = new IggyGlyph() { Raw = template?.Raw.ToArray() ?? CreateGlyphRaw() };
            glyph.HasCurves = vertices.Any(vertex => vertex.Type == IggyVertexType.CurveTo);

            if (vertices.Count == 0)
                return glyph;

            //Vanilla sub-shape bounds include the curve control points
            var points = vertices.Select(vertex => (vertex.X, vertex.Y))
                .Concat(vertices.Where(vertex => vertex.Type == IggyVertexType.CurveTo).Select(vertex => (X: vertex.ControlX, Y: vertex.ControlY))).ToList();
            var sub = new IggySubShape() { Raw = template?.SubShapes.FirstOrDefault()?.Raw.ToArray() ?? CreateSubShapeRaw(), Vertices = vertices };
            sub.Bounds = new IggyRect() { XMin = points.Min(point => point.X), YMin = points.Min(point => point.Y), XMax = points.Max(point => point.X), YMax = points.Max(point => point.Y) };
            glyph.SubShapes.Add(sub);
            return glyph;
        }

        private static byte[] CreateGlyphRaw()
        {
            byte[] raw = new byte[IggyLayout.Bits64.Size(IggyStruct.ShapeContainer)];
            Utils.ReplaceRange(raw, BitConverter.GetBytes(IggyLayout.NULL_POINTER), 0x18);
            return raw;
        }

        private static byte[] CreateSubShapeRaw()
        {
            var sub = new IggySubShape() { Raw = new byte[IggyLayout.Bits64.Size(IggyStruct.SubShape)], NoLines = true };

            foreach (int slot in new[] { 0x20, 0x28, 0x30 })
                Utils.ReplaceRange(sub.Raw, BitConverter.GetBytes(IggyLayout.NULL_POINTER), slot);

            return sub.Raw;
        }

        private static IggyRect GetBounds(List<IggyGlyph> glyphs, IggyRect old)
        {
            var bounds = glyphs.SelectMany(glyph => glyph.SubShapes).Select(sub => sub.Bounds).ToList();

            if (bounds.Count == 0)
                return old;

            return new IggyRect() { XMin = bounds.Min(rect => rect.XMin), YMin = bounds.Min(rect => rect.YMin), XMax = bounds.Max(rect => rect.XMax), YMax = bounds.Max(rect => rect.YMax) };
        }
        #endregion
    }

    internal struct TrueTypePoint
    {
        public int X, Y;
        public bool OnCurve;
    }

    internal class TrueTypeGlyph
    {
        public List<List<TrueTypePoint>> Contours { get; set; } = new List<List<TrueTypePoint>>();
        public int Advance { get; set; }
    }

    internal class TrueTypeFont
    {
        private const uint TRUETYPE_VERSION = 0x00010000;
        private const uint HEAD_MAGIC = 0x5F0F3CF5;
        private const uint CHECKSUM_BASE = 0xB1B0AFBA;
        private const int FORMAT4_MAX_LENGTH = ushort.MaxValue;
        internal const int KERN_PAIR_SIZE = 6;
        internal const int KERN_SUBTABLE_HEADER = 14;
        internal const int TABLE_DIRECTORY_HEADER = 12;
        internal const int TABLE_RECORD_SIZE = 16;

        public string FamilyName { get; set; }
        public int UnitsPerEm { get; set; }
        public int Ascender { get; set; }
        public int Descender { get; set; }
        public int LineGap { get; set; }
        public uint CodePages { get; set; } = 1;
        public List<TrueTypeGlyph> Glyphs { get; set; } = new List<TrueTypeGlyph>();
        public SortedDictionary<int, int> CharacterMap { get; set; } = new SortedDictionary<int, int>();
        public List<(int Left, int Right, short Value)> Kerning { get; set; } = new List<(int Left, int Right, short Value)>();

        private struct Box
        {
            public int XMin, YMin, XMax, YMax;
            public bool Empty;
        }

        public byte[] Save()
        {
            if (Glyphs.Count == 0 || Glyphs.Count > ushort.MaxValue)
                throw new InvalidDataException($"TrueTypeFont: a font needs 1 to {ushort.MaxValue} glyphs, this one has {Glyphs.Count}.");

            if (UnitsPerEm < 16 || UnitsPerEm > 16384)
                throw new InvalidDataException($"TrueTypeFont: units per em must be 16 to 16384, not {UnitsPerEm}.");

            List<Box> boxes = Glyphs.Select(GetBox).ToList();
            var tables = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
            tables["glyf"] = WriteGlyf(boxes, out byte[] loca);
            tables["loca"] = loca;
            tables["cmap"] = WriteCmap();
            tables["hmtx"] = WriteHmtx(boxes);
            tables["hhea"] = WriteHhea(boxes);
            tables["head"] = WriteHead(boxes);
            tables["maxp"] = WriteMaxp();
            tables["name"] = WriteName();
            tables["post"] = WritePost();
            tables["OS/2"] = WriteOs2(boxes);

            if (Kerning.Count > 0)
                tables["kern"] = WriteKern();

            return WriteFile(tables);
        }

        private Box GetBox(TrueTypeGlyph glyph)
        {
            var points = glyph.Contours.SelectMany(contour => contour).ToList();

            if (points.Count == 0)
                return new Box() { Empty = true };

            foreach (TrueTypePoint point in points)
            {
                if (point.X < short.MinValue || point.X > short.MaxValue || point.Y < short.MinValue || point.Y > short.MaxValue)
                    throw new InvalidDataException($"TrueTypeFont: point {point.X}, {point.Y} does not fit in 16 bits.");
            }

            return new Box() { XMin = points.Min(point => point.X), YMin = points.Min(point => point.Y), XMax = points.Max(point => point.X), YMax = points.Max(point => point.Y) };
        }

        private Box GetFontBox(List<Box> boxes)
        {
            var used = boxes.Where(box => !box.Empty).ToList();

            if (used.Count == 0)
                return new Box();

            return new Box() { XMin = used.Min(box => box.XMin), YMin = used.Min(box => box.YMin), XMax = used.Max(box => box.XMax), YMax = used.Max(box => box.YMax) };
        }

        private byte[] WriteGlyf(List<Box> boxes, out byte[] loca)
        {
            var glyf = new List<byte>();
            var offsets = new List<uint>();

            for (int i = 0; i < Glyphs.Count; i++)
            {
                offsets.Add((uint)glyf.Count);

                if (boxes[i].Empty)
                    continue;

                WriteSimpleGlyph(glyf, Glyphs[i], boxes[i]);

                while (glyf.Count % 4 != 0)
                    glyf.Add(0);
            }

            offsets.Add((uint)glyf.Count);
            loca = offsets.SelectMany(offset => BigEndianConverter.GetBytes(offset)).ToArray();
            return glyf.ToArray();
        }

        private static void WriteSimpleGlyph(List<byte> glyf, TrueTypeGlyph glyph, Box box)
        {
            const byte ON_CURVE = 1, X_SHORT = 2, Y_SHORT = 4, X_SAME_OR_POSITIVE = 0x10, Y_SAME_OR_POSITIVE = 0x20;

            var contours = glyph.Contours.Where(contour => contour.Count > 0).ToList();
            AddShort(glyf, contours.Count);
            AddShort(glyf, box.XMin);
            AddShort(glyf, box.YMin);
            AddShort(glyf, box.XMax);
            AddShort(glyf, box.YMax);

            int end = -1;

            foreach (var contour in contours)
            {
                end += contour.Count;
                AddUShort(glyf, end);
            }

            AddUShort(glyf, 0);

            var flags = new List<byte>();
            var xs = new List<byte>();
            var ys = new List<byte>();
            int x = 0, y = 0;

            foreach (TrueTypePoint point in contours.SelectMany(contour => contour))
            {
                byte flag = point.OnCurve ? ON_CURVE : (byte)0;
                flag |= AddDelta(xs, point.X - x, X_SHORT, X_SAME_OR_POSITIVE);
                flag |= AddDelta(ys, point.Y - y, Y_SHORT, Y_SAME_OR_POSITIVE);
                flags.Add(flag);
                x = point.X;
                y = point.Y;
            }

            glyf.AddRange(flags);
            glyf.AddRange(xs);
            glyf.AddRange(ys);
        }

        private static byte AddDelta(List<byte> bytes, int delta, byte shortFlag, byte sameOrPositiveFlag)
        {
            if (delta == 0)
                return sameOrPositiveFlag;

            if (Math.Abs(delta) < 256)
            {
                bytes.Add((byte)Math.Abs(delta));
                return (byte)(shortFlag | (delta > 0 ? sameOrPositiveFlag : 0));
            }

            AddShort(bytes, delta);
            return 0;
        }

        private byte[] WriteCmap()
        {
            var codes = CharacterMap.Where(pair => pair.Key >= 0 && pair.Key <= 0x10FFFF).ToList();
            var runs = new List<(int Start, int End, int Glyph)>();

            foreach (var pair in codes)
            {
                if (runs.Count > 0 && runs[runs.Count - 1].End == pair.Key - 1 && runs[runs.Count - 1].Glyph + pair.Key - runs[runs.Count - 1].Start == pair.Value)
                    runs[runs.Count - 1] = (runs[runs.Count - 1].Start, pair.Key, runs[runs.Count - 1].Glyph);
                else
                    runs.Add((pair.Key, pair.Key, pair.Value));
            }

            //Format 4 maps only BMP codes below 0xFFFF and its length is 16 bits
            var bmpRuns = runs.Where(run => run.End < 0xFFFF).ToList();
            int fittingSegments = (FORMAT4_MAX_LENGTH - 16) / 8 - 1;
            bool needsFormat12 = bmpRuns.Count != runs.Count || bmpRuns.Count > fittingSegments;
            byte[] format4 = WriteCmapFormat4(bmpRuns.Take(fittingSegments).ToList());
            byte[] format12 = needsFormat12 ? WriteCmapFormat12(runs) : null;

            var records = new List<(ushort Platform, ushort Encoding, byte[] Table)>() { (0, 3, format4) };

            if (needsFormat12)
                records.Add((0, 4, format12));

            records.Add((3, 1, format4));

            if (needsFormat12)
                records.Add((3, 10, format12));

            var cmap = new List<byte>();
            AddUShort(cmap, 0);
            AddUShort(cmap, records.Count);
            int offset = 4 + 8 * records.Count;
            int format12Offset = offset + format4.Length;

            foreach (var record in records)
            {
                AddUShort(cmap, record.Platform);
                AddUShort(cmap, record.Encoding);
                cmap.AddRange(BigEndianConverter.GetBytes((uint)(record.Table == format4 ? offset : format12Offset)));
            }

            cmap.AddRange(format4);

            if (needsFormat12)
                cmap.AddRange(format12);

            return cmap.ToArray();
        }

        private static byte[] WriteCmapFormat4(List<(int Start, int End, int Glyph)> runs)
        {
            var segments = runs.Select(run => (run.Start, run.End, Delta: run.Glyph - run.Start)).ToList();
            segments.Add((0xFFFF, 0xFFFF, 1));
            int count = segments.Count;
            int entrySelector = (int)Math.Floor(Math.Log(count, 2));
            int searchRange = 2 * (1 << entrySelector);

            var table = new List<byte>();
            AddUShort(table, 4);
            AddUShort(table, 16 + 8 * count);
            AddUShort(table, 0);
            AddUShort(table, 2 * count);
            AddUShort(table, searchRange);
            AddUShort(table, entrySelector);
            AddUShort(table, 2 * count - searchRange);

            foreach (var segment in segments)
                AddUShort(table, segment.End);

            AddUShort(table, 0);

            foreach (var segment in segments)
                AddUShort(table, segment.Start);

            foreach (var segment in segments)
                AddUShort(table, segment.Delta & 0xFFFF);

            foreach (var segment in segments)
                AddUShort(table, 0);

            return table.ToArray();
        }

        private static byte[] WriteCmapFormat12(List<(int Start, int End, int Glyph)> runs)
        {
            var table = new List<byte>();
            AddUShort(table, 12);
            AddUShort(table, 0);
            table.AddRange(BigEndianConverter.GetBytes((uint)(16 + 12 * runs.Count)));
            table.AddRange(BigEndianConverter.GetBytes(0u));
            table.AddRange(BigEndianConverter.GetBytes((uint)runs.Count));

            foreach (var run in runs)
            {
                table.AddRange(BigEndianConverter.GetBytes((uint)run.Start));
                table.AddRange(BigEndianConverter.GetBytes((uint)run.End));
                table.AddRange(BigEndianConverter.GetBytes((uint)run.Glyph));
            }

            return table.ToArray();
        }

        private byte[] WriteHmtx(List<Box> boxes)
        {
            var hmtx = new List<byte>();

            for (int i = 0; i < Glyphs.Count; i++)
            {
                AddUShort(hmtx, Glyphs[i].Advance);
                AddShort(hmtx, boxes[i].Empty ? 0 : boxes[i].XMin);
            }

            return hmtx.ToArray();
        }

        private byte[] WriteHhea(List<Box> boxes)
        {
            var used = Enumerable.Range(0, Glyphs.Count).Where(i => !boxes[i].Empty).ToList();
            var hhea = new List<byte>();
            hhea.AddRange(BigEndianConverter.GetBytes(TRUETYPE_VERSION));
            AddShort(hhea, Ascender);
            AddShort(hhea, Descender);
            AddShort(hhea, LineGap);
            AddUShort(hhea, Glyphs.Max(glyph => glyph.Advance));
            AddShort(hhea, used.Count > 0 ? used.Min(i => boxes[i].XMin) : 0);
            AddShort(hhea, used.Count > 0 ? used.Min(i => Glyphs[i].Advance - boxes[i].XMax) : 0);
            AddShort(hhea, used.Count > 0 ? used.Max(i => boxes[i].XMax) : 0);
            AddShort(hhea, 1);
            AddShort(hhea, 0);
            AddShort(hhea, 0);
            hhea.AddRange(new byte[8]);
            AddShort(hhea, 0);
            AddUShort(hhea, Glyphs.Count);
            return hhea.ToArray();
        }

        private byte[] WriteHead(List<Box> boxes)
        {
            const ushort FLAGS = 0x000B;
            Box font = GetFontBox(boxes);
            var head = new List<byte>();
            head.AddRange(BigEndianConverter.GetBytes(TRUETYPE_VERSION));
            head.AddRange(BigEndianConverter.GetBytes(TRUETYPE_VERSION));
            head.AddRange(BigEndianConverter.GetBytes(0u));
            head.AddRange(BigEndianConverter.GetBytes(HEAD_MAGIC));
            AddUShort(head, FLAGS);
            AddUShort(head, UnitsPerEm);
            //Created and modified: a fixed date, so the same font always gives the same bytes
            ulong date = (ulong)(new DateTime(2024, 1, 1) - new DateTime(1904, 1, 1)).TotalSeconds;
            head.AddRange(BigEndianConverter.GetBytes(date));
            head.AddRange(BigEndianConverter.GetBytes(date));
            AddShort(head, font.XMin);
            AddShort(head, font.YMin);
            AddShort(head, font.XMax);
            AddShort(head, font.YMax);
            AddUShort(head, 0);
            AddUShort(head, 8);
            AddShort(head, 2);
            AddShort(head, 1);
            AddShort(head, 0);
            return head.ToArray();
        }

        private byte[] WriteMaxp()
        {
            var maxp = new List<byte>();
            maxp.AddRange(BigEndianConverter.GetBytes(TRUETYPE_VERSION));
            AddUShort(maxp, Glyphs.Count);
            AddUShort(maxp, Glyphs.Max(glyph => glyph.Contours.Sum(contour => contour.Count)));
            AddUShort(maxp, Glyphs.Max(glyph => glyph.Contours.Count(contour => contour.Count > 0)));
            AddUShort(maxp, 0);
            AddUShort(maxp, 0);
            AddUShort(maxp, 2);
            maxp.AddRange(new byte[16]);
            return maxp.ToArray();
        }

        private byte[] WriteName()
        {
            string postScriptName = new string(FamilyName.Where(c => c > ' ' && c < 0x7F && "[](){}<>/%".IndexOf(c) < 0).ToArray());

            if (postScriptName.Length == 0)
                postScriptName = "IggyFont";

            var names = new List<(ushort Id, string Text)>()
            {
                (1, FamilyName),
                (2, "Regular"),
                (3, FamilyName + " Regular"),
                (4, FamilyName),
                (5, "Version 1.000"),
                (6, postScriptName)
            };

            byte[][] strings = names.Select(name => Encoding.BigEndianUnicode.GetBytes(name.Text)).ToArray();
            var table = new List<byte>();
            AddUShort(table, 0);
            AddUShort(table, names.Count);
            AddUShort(table, 6 + 12 * names.Count);
            int offset = 0;

            for (int i = 0; i < names.Count; i++)
            {
                AddUShort(table, 3);
                AddUShort(table, 1);
                AddUShort(table, 0x409);
                AddUShort(table, names[i].Id);
                AddUShort(table, strings[i].Length);
                AddUShort(table, offset);
                offset += strings[i].Length;
            }

            foreach (byte[] text in strings)
                table.AddRange(text);

            return table.ToArray();
        }

        private byte[] WritePost()
        {
            var post = new List<byte>();
            post.AddRange(BigEndianConverter.GetBytes(0x00030000u));
            post.AddRange(BigEndianConverter.GetBytes(0u));
            AddShort(post, -UnitsPerEm / 10);
            AddShort(post, UnitsPerEm / 20);
            post.AddRange(new byte[20]);
            return post.ToArray();
        }

        private byte[] WriteOs2(List<Box> boxes)
        {
            const ushort WEIGHT_REGULAR = 400, WIDTH_NORMAL = 5, FS_SELECTION_REGULAR = 0x40;
            Box font = GetFontBox(boxes);
            var used = Enumerable.Range(0, Glyphs.Count).Where(i => Glyphs[i].Advance > 0).ToList();
            int averageWidth = used.Count > 0 ? (int)Math.Round(used.Average(i => Glyphs[i].Advance)) : 0;
            int em = UnitsPerEm;
            var mapped = CharacterMap.Keys.Where(code => code <= 0xFFFF).ToList();

            var os2 = new List<byte>();
            AddUShort(os2, 4);
            AddShort(os2, averageWidth);
            AddUShort(os2, WEIGHT_REGULAR);
            AddUShort(os2, WIDTH_NORMAL);
            AddUShort(os2, 0);
            foreach (int value in new[] { em * 65 / 100, em * 60 / 100, 0, em * 7 / 100, em * 65 / 100, em * 60 / 100, 0, em * 35 / 100, em / 20, em * 25 / 100 })
                AddShort(os2, value);

            AddShort(os2, 0);
            os2.AddRange(new byte[10]);
            os2.AddRange(new byte[16]);
            os2.AddRange(Encoding.ASCII.GetBytes("NONE"));
            AddUShort(os2, FS_SELECTION_REGULAR);
            AddUShort(os2, mapped.Count > 0 ? mapped.Min() : 0);
            AddUShort(os2, mapped.Count > 0 ? mapped.Max() : 0);
            AddShort(os2, Ascender);
            AddShort(os2, Descender);
            AddShort(os2, LineGap);
            //Windows clips glyphs outside the win ascent and descent
            AddUShort(os2, Math.Max(Ascender, font.YMax));
            AddUShort(os2, Math.Max(-Descender, -font.YMin));
            os2.AddRange(BigEndianConverter.GetBytes(CodePages));
            os2.AddRange(BigEndianConverter.GetBytes(0u));
            AddShort(os2, GetHeight('x'));
            AddShort(os2, GetHeight('H'));
            AddUShort(os2, 0);
            AddUShort(os2, ' ');
            AddUShort(os2, 0);
            return os2.ToArray();
        }

        private int GetHeight(char code)
        {
            if (!CharacterMap.TryGetValue(code, out int glyph))
                return 0;

            var points = Glyphs[glyph].Contours.SelectMany(contour => contour).ToList();
            return points.Count > 0 ? points.Max(point => point.Y) : 0;
        }

        private byte[] WriteKern()
        {
            //A format 0 subtable length is 16 bits
            int maxPairs = (ushort.MaxValue - KERN_SUBTABLE_HEADER) / KERN_PAIR_SIZE;

            if (Kerning.Count > maxPairs)
                throw new InvalidDataException($"TrueTypeFont: {Kerning.Count} kerning pairs do not fit in one kern subtable (at most {maxPairs}).");

            var pairs = Kerning.OrderBy(pair => pair.Left).ThenBy(pair => pair.Right).ToList();
            int entrySelector = (int)Math.Floor(Math.Log(pairs.Count, 2));
            int searchRange = KERN_PAIR_SIZE * (1 << entrySelector);

            var kern = new List<byte>();
            AddUShort(kern, 0);
            AddUShort(kern, 1);
            AddUShort(kern, 0);
            AddUShort(kern, KERN_SUBTABLE_HEADER + KERN_PAIR_SIZE * pairs.Count);
            AddUShort(kern, 1);
            AddUShort(kern, pairs.Count);
            AddUShort(kern, searchRange);
            AddUShort(kern, entrySelector);
            AddUShort(kern, KERN_PAIR_SIZE * pairs.Count - searchRange);

            foreach (var pair in pairs)
            {
                AddUShort(kern, pair.Left);
                AddUShort(kern, pair.Right);
                AddShort(kern, pair.Value);
            }

            return kern.ToArray();
        }

        private static byte[] WriteFile(SortedDictionary<string, byte[]> tables)
        {
            int count = tables.Count;
            int entrySelector = (int)Math.Floor(Math.Log(count, 2));
            int searchRange = TABLE_RECORD_SIZE * (1 << entrySelector);

            var file = new List<byte>();
            file.AddRange(BigEndianConverter.GetBytes(TRUETYPE_VERSION));
            AddUShort(file, count);
            AddUShort(file, searchRange);
            AddUShort(file, entrySelector);
            AddUShort(file, TABLE_RECORD_SIZE * count - searchRange);

            int offset = TABLE_DIRECTORY_HEADER + TABLE_RECORD_SIZE * count;
            int headOffset = 0;

            foreach (var table in tables)
            {
                file.AddRange(Encoding.ASCII.GetBytes(table.Key));
                file.AddRange(BigEndianConverter.GetBytes(GetChecksum(table.Value)));
                file.AddRange(BigEndianConverter.GetBytes((uint)offset));
                file.AddRange(BigEndianConverter.GetBytes((uint)table.Value.Length));

                if (table.Key == "head")
                    headOffset = offset;

                offset += (table.Value.Length + 3) & ~3;
            }

            foreach (byte[] table in tables.Values)
            {
                file.AddRange(table);

                while (file.Count % 4 != 0)
                    file.Add(0);
            }

            byte[] bytes = file.ToArray();
            Utils.ReplaceRange(bytes, BigEndianConverter.GetBytes(unchecked(CHECKSUM_BASE - GetChecksum(bytes))), headOffset + 8);
            return bytes;
        }

        private static uint GetChecksum(byte[] bytes)
        {
            uint sum = 0;

            for (int i = 0; i < bytes.Length; i += 4)
            {
                uint value = 0;

                for (int j = 0; j < 4; j++)
                    value = (value << 8) | (i + j < bytes.Length ? bytes[i + j] : 0u);

                sum = unchecked(sum + value);
            }

            return sum;
        }

        private static void AddUShort(List<byte> bytes, int value) => bytes.AddRange(BigEndianConverter.GetBytes((ushort)value));

        private static void AddShort(List<byte> bytes, int value) => bytes.AddRange(BigEndianConverter.GetBytes(checked((short)value)));
    }
}
