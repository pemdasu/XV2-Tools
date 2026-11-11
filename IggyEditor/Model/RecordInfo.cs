using System;
using System.Globalization;
using Xv2CoreLib.Iggy;
using Xv2CoreLib.IggyTexture;

namespace IggyEditor.Model
{
    public static class RecordInfo
    {
        //Edit text sizes and margins are in twips
        public const double TWIPS = 20;

        public static string GetTypeName(IggyRecord record)
        {
            switch (record?.Type)
            {
                case RecordType.Shape: return "Shape";
                case RecordType.MorphShape: return "Morph shape";
                case RecordType.Sprite: return "Sprite";
                case RecordType.Bitmap: return "Bitmap";
                case RecordType.EditText: return "Edit text";
                case RecordType.Font: return "Font";
                default: return "Missing";
            }
        }

        public static string GetDdsSummary(byte[] dds)
        {
            if (dds == null || dds.Length == 0)
                return "No data";

            var header = IggyTextureFile.ReadDdsHeader(dds);

            if (header == null)
                return $"Not a DDS ({dds.Length} bytes)";

            string fourCc = header.Value.FourCC.TrimEnd('\0');
            return $"{header.Value.Width} x {header.Value.Height}, {(fourCc.Length > 0 ? fourCc : $"{header.Value.Bits} bit")}";
        }

        public static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

        public static string Em(ushort swfUnits) => $"{Number(swfUnits / IggyFontTtf.SWF_EM)} em ({swfUnits})";

        public static string Rect(IggyRect rect) => $"{Number(rect.XMin)}, {Number(rect.YMin)} to {Number(rect.XMax)}, {Number(rect.YMax)}";

        public static string Color(uint rgba) => $"#{(byte)rgba:X2}{(byte)(rgba >> 8):X2}{(byte)(rgba >> 16):X2}{(byte)(rgba >> 24):X2}";

        //Iggy stores RGBA bytes, read as a little endian u32 with red in the low byte
        public static System.Windows.Media.Color ToColor(uint rgba) => System.Windows.Media.Color.FromArgb((byte)(rgba >> 24), (byte)rgba, (byte)(rgba >> 8), (byte)(rgba >> 16));

        public static uint ToRgba(System.Windows.Media.Color color) => color.R | (uint)color.G << 8 | (uint)color.B << 16 | (uint)color.A << 24;
    }

    /// <summary>
    /// A placement matrix as position, scale, rotation and skew in degrees. x' = A*x + C*y + Tx, y' = B*x + D*y + Ty, with
    /// the x axis (A, B) at Rotation and the y axis (C, D) at Rotation + Skew + 90 degrees.
    /// </summary>
    public struct MatrixParts
    {
        public double X, Y, ScaleX, ScaleY, Rotation, Skew;

        public static MatrixParts From(IggyMatrix matrix)
        {
            double scaleX = Math.Sqrt(matrix.A * matrix.A + matrix.B * matrix.B);
            //A flipped matrix keeps the x axis and flips the y axis
            double scaleY = Math.Sqrt(matrix.C * matrix.C + matrix.D * matrix.D) * (matrix.A * matrix.D - matrix.B * matrix.C < 0 ? -1 : 1);
            double rotation = Math.Atan2(matrix.B, matrix.A);
            double yAngle = scaleY < 0 ? Math.Atan2(matrix.C, -matrix.D) : Math.Atan2(-matrix.C, matrix.D);
            return new MatrixParts() { X = matrix.Tx, Y = matrix.Ty, ScaleX = scaleX, ScaleY = scaleY, Rotation = Degrees(rotation), Skew = Normalize(Degrees(yAngle - rotation)) };
        }

        public IggyMatrix ToMatrix()
        {
            double rotation = Radians(Rotation), yAngle = Radians(Rotation + Skew);
            return new IggyMatrix()
            {
                A = (float)(ScaleX * Math.Cos(rotation)),
                B = (float)(ScaleX * Math.Sin(rotation)),
                C = (float)(-ScaleY * Math.Sin(yAngle)),
                D = (float)(ScaleY * Math.Cos(yAngle)),
                Tx = (float)X,
                Ty = (float)Y
            };
        }

        private static double Degrees(double radians) => radians * 180 / Math.PI;

        private static double Radians(double degrees) => degrees * Math.PI / 180;

        private static double Normalize(double degrees) => degrees > 180 ? degrees - 360 : degrees <= -180 ? degrees + 360 : degrees;
    }
}
