using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows.Media;
using IggyEditor.Model;
using IggyEditor.Rendering;
using Xv2CoreLib.Iggy;
using Xv2CoreLib.IggyTexture;

namespace IggyEditor.ViewModel
{
    public class MovieViewModel
    {
        public string File { get; }
        public string Stage { get; }
        public string FrameRate { get; }
        public int Records { get; }
        public int Exports { get; }
        public int AbcClasses { get; }
        public TimelineInfo Timeline { get; }
        public List<InfoRow> Imports { get; }
        public bool HasImports => Imports.Count > 0;
        public List<InfoRow> Textures { get; }

        public MovieViewModel(IggyDocument document)
        {
            File = document.Source.Describe(document.Path);
            Stage = RecordInfo.Rect(document.Stage);
            FrameRate = RecordInfo.Number(document.FrameRate);
            Records = document.Records.Count;
            Exports = document.Exports.Count;
            AbcClasses = document.Abc?.Instances.Count ?? 0;
            Timeline = new TimelineInfo(document.RootTimeline);
            Imports = document.Imports.Select(import => new InfoRow()
            {
                Name = import.Path,
                Value = document.MissingImports.Contains(import.Path) ? IggyDocument.MISSING_IMPORT : "Loaded"
            }).ToList();
            Textures = document.GetAllDocuments().Select(loaded => new InfoRow()
            {
                Name = Path.GetFileName(loaded.Path),
                Value = (loaded.Textures == null ? "No .iggytex" : $"{loaded.Textures.Entries.Count} in {Path.GetFileName(loaded.TexturePath)}") +
                    (loaded.Ted != null ? $", {loaded.Ted.Entries.Count} in {Path.GetFileName(loaded.TedPath)}" : "")
            }).ToList();
        }
    }

    public class SpriteViewModel
    {
        public int DepthCount { get; }
        public string ScalingGrid { get; }
        public TimelineInfo Timeline { get; }

        public SpriteViewModel(IggySprite sprite)
        {
            DepthCount = sprite.DepthCount;
            ScalingGrid = sprite.ScalingGrid.HasValue ? RecordInfo.Rect(sprite.ScalingGrid.Value) : "None";
            Timeline = new TimelineInfo(sprite.Commands);
        }
    }

    public class FontViewModel
    {
        public string Name { get; }
        public int Glyphs { get; }
        public string Ascent { get; }
        public string Descent { get; }
        public string Leading { get; }
        public int Version { get; }
        public int KerningPairs { get; }
        public ImageSource Sample { get; }

        public FontViewModel(IggyFont font)
        {
            Name = font.Name ?? "";
            Glyphs = font.GlyphCount;
            Ascent = RecordInfo.Em(font.Ascent);
            Descent = RecordInfo.Em(font.Descent);
            Leading = RecordInfo.Em(font.Leading);
            Version = font.Version;
            KerningPairs = font.Kerning.Count;
            Sample = TextImage.DrawFontSample(font);
        }
    }

    public class TextureViewModel
    {
        public int TextureId { get; }
        public int SourceId { get; }
        public string Dds { get; }
        public int Bytes { get; }

        public TextureViewModel(IggyTextureEntry texture)
        {
            TextureId = texture.TextureId;
            SourceId = texture.SourceId;
            Dds = texture.IsNull() ? "No data" : RecordInfo.GetDdsSummary(texture.Data);
            Bytes = texture.Data?.Length ?? 0;
        }
    }

    public class AbcClassViewModel
    {
        public string Name { get; }
        public string Export { get; }

        public AbcClassViewModel(IggyDocument document, string name)
        {
            var export = document.Exports.FirstOrDefault(item => item.Name == name);
            Name = name;
            Export = export.Name != null ? $"Character {export.CharacterId}" : "Not exported";
        }
    }
}
