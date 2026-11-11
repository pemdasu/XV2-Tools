using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Xv2CoreLib;
using Xv2CoreLib.ABC;
using Xv2CoreLib.Iggy;
using Xv2CoreLib.IggyTexture;
using Xv2CoreLib.Resource;
using Xv2CoreLib.Resource.App;
using Version = Xv2CoreLib.BCS.Version;

namespace IggyEditor.Model
{
    public class IggyDocument
    {
        public string Path { get; private set; }
        public MovieSource Source { get; private set; }
        public IggyMovie Movie { get; }
        public Dictionary<int, IggyRecord> Records { get; } = new Dictionary<int, IggyRecord>();
        public List<IggyTimelineCommand> RootTimeline { get; }
        public List<(string Name, int CharacterId)> Exports { get; }
        public List<(string Path, int SymbolCount)> Imports { get; }
        //Code edits replace the whole object (Edits.SetAbc), so undo keeps the old one.
        public Abc Abc { get; set; }
        //The found imports, by the path the movie imports them with
        public List<(string ImportPath, IggyDocument Library)> Libraries { get; } = new List<(string ImportPath, IggyDocument Library)>();
        public List<string> MissingImports { get; } = new List<string>();

        //Set by LoadTextures. Null when the movie has no .iggytex.
        public IggyTextureFile Textures { get; private set; }
        public string TexturePath { get; private set; }
        //Set by LoadTextures. Null when the movie has no .iggyted.
        public IggyTextureFile Ted { get; private set; }
        public string TedPath { get; private set; }
        //A bitmap has entries under its ID in both files
        public IEnumerable<IggyTextureFile> TextureFiles => new[] { Textures, Ted }.Where(file => file != null);
        //The .iggyted entries with the pixels the game installs for each ID. Builds a new list on each call.
        public List<IggyTextureEntry> TedTextures => Ted?.Entries.Select(GetTedTexture).ToList();

        //Never cleared, because writing an unchanged ABC gives the same bytes, and an undo after a save must still be written
        public bool AbcChanged { get; set; }
        public HashSet<int> ChangedTextures { get; } = new HashSet<int>();
        public bool TexturesChanged => ChangedTextures.Count > 0;
        public bool Unsaved { get; private set; }

        public event EventHandler Changed;

        public IggyRect Stage { get; }
        public float FrameRate { get; }

        public const ushort TED_OWN_DATA = 0xFFFF;
        //Character ID 0 is the main timeline (as in the export table), so it names the root timeline in edits
        public const int ROOT_TIMELINE = 0;
        public const string ROOT_TIMELINE_NAME = "Main timeline";
        public const string MISSING_IMPORT = "Not found next to the movie or in system/iggy";

        private readonly IggyFile file;
        private string folder;
        private readonly string name;

        /// <param name="language">Picks the font library files, see <see cref="MovieSource.FindLibrary"/>.</param>
        /// <param name="loaded">Movies already loaded by path, so a shared library loads once.</param>
        public IggyDocument(string path, MovieSource source, string language, Dictionary<string, IggyDocument> loaded = null)
        {
            Path = path;
            Source = source;
            folder = source.GetFolder(path);
            name = System.IO.Path.GetFileNameWithoutExtension(path);
            file = IggyFile.Load(source.Read(path));
            Movie = new IggyMovie(file);

            foreach (int id in Movie.GetRecordIds().Values.OrderBy(id => id))
                Records[id] = Movie.ReadRecord(id);

            RootTimeline = Movie.ReadRootTimeline();
            Exports = Movie.GetExports();
            Imports = Movie.GetImports();
            byte[] abc = Movie.GetAbc();
            Abc = abc != null ? Abc.Read(abc) : null;

            Stage = Movie.Stage;
            FrameRate = Movie.FrameRate;

            LoadLibraries(language, loaded);
        }

        public void LoadLibraries(string language, Dictionary<string, IggyDocument> loaded = null)
        {
            loaded ??= new Dictionary<string, IggyDocument>(StringComparer.OrdinalIgnoreCase);
            loaded[Source.GetKey(Path)] = this;
            Libraries.Clear();
            MissingImports.Clear();

            foreach (var import in Imports)
            {
                string libraryPath = Source.FindLibrary(folder, import.Path, language);

                if (libraryPath == null)
                    MissingImports.Add(import.Path);
                else if (loaded.TryGetValue(Source.GetKey(libraryPath), out IggyDocument library))
                    Libraries.Add((import.Path, library));
                else
                    Libraries.Add((import.Path, new IggyDocument(libraryPath, Source, language, loaded)));
            }
        }

        /// <summary>This movie and every library it imports, each once.</summary>
        public List<IggyDocument> GetAllDocuments()
        {
            var result = new List<IggyDocument>() { this };

            for (int i = 0; i < result.Count; i++)
                result.AddRange(result[i].Libraries.Select(import => import.Library).Where(library => !result.Contains(library)));

            return result;
        }

        /// <summary>
        /// Language codes that have a name_code.iggytex for this movie or one of its libraries, in the game's language order.
        /// All languages when a font library is imported, because the font file depends on the language.
        /// </summary>
        public List<string> GetLanguages()
        {
            var documents = GetAllDocuments();

            if (documents.Any(document => document.Imports.Any(import => MovieSource.HasLanguageFiles(import.Path))))
                return Xenoverse2.LanguageSuffixNoExt.ToList();

            return Xenoverse2.LanguageSuffixNoExt.Where(language => documents.Any(document => document.HasLanguageTexture(language))).ToList();
        }

        /// <summary>
        /// Load name_language.iggytex for this movie and its libraries. A movie without that file uses name.iggytex, the
        /// file with no language (OPTION and POPUP_PAUSE have only that one, CMN_MENU_BATTLE has only language files).
        /// Also loads name.iggyted when it exists (LOBYHUD has one).
        /// </summary>
        public void LoadTextures(string language)
        {
            foreach (IggyDocument document in GetAllDocuments())
            {
                string path = document.GetTexturePath(document.HasLanguageTexture(language) ? language : null);
                document.TexturePath = Source.Exists(path) ? path : null;
                document.Textures = document.TexturePath != null ? IggyTextureFile.Load(Source.Read(path)) : null;

                string tedPath = Source.Combine(document.folder, document.name + ".iggyted");
                document.TedPath = Source.Exists(tedPath) ? tedPath : null;
                document.Ted = document.TedPath != null ? IggyTextureFile.Load(Source.Read(tedPath)) : null;
            }
        }

        private IggyTextureEntry GetTedTexture(IggyTextureEntry entry)
        {
            return new IggyTextureEntry()
            {
                TextureId = entry.TextureId,
                SourceId = entry.SourceId,
                Reserved = entry.Reserved,
                Data = entry.SourceId == TED_OWN_DATA ? entry.Data : Textures?.Entries.FirstOrDefault(source => source.TextureId == entry.SourceId)?.Data
            };
        }

        //name_language.iggytex belongs to the movie name_language.iggy when that exists, for example sysfont01_ab_kr.iggytex to the Korean font
        private bool HasLanguageTexture(string language)
        {
            return language != null && Source.Exists(GetTexturePath(language)) && !Source.Exists(Source.Combine(folder, $"{name}_{language}.iggy"));
        }

        private string GetTexturePath(string language)
        {
            return Source.Combine(folder, language != null ? $"{name}_{language}.iggytex" : $"{name}.iggytex");
        }

        //New objects go to the stage center on the main timeline and to the origin in a sprite
        public (float X, float Y) GetNewPosition(int ownerId)
        {
            if (ownerId != ROOT_TIMELINE)
                return (0, 0);

            return ((Stage.XMin + Stage.XMax) / 2, (Stage.YMin + Stage.YMax) / 2);
        }

        public IggyRecord GetRecord(int characterId)
        {
            return Records.TryGetValue(characterId, out IggyRecord record) ? record : null;
        }

        /// <summary>
        /// The record a place creates: its character in this movie, or the export bound to its AS3 class name in this
        /// movie or an imported library. Null when neither is known.
        /// </summary>
        public (IggyDocument Document, int CharacterId)? GetPlacedRecord(IggyPlace place)
        {
            if (place.Character.HasValue)
                return (this, place.Character.Value);

            return place.ClassName != null ? FindExport(place.ClassName) : null;
        }

        private (IggyDocument Document, int CharacterId)? FindExport(string className)
        {
            int id = Exports.FirstOrDefault(export => export.Name == className).CharacterId;

            if (id != 0)
                return (this, id);

            foreach (var (_, library) in Libraries)
            {
                var found = library.FindExport(className);

                if (found.HasValue)
                    return found;
            }

            return null;
        }

        public string GetExportName(int characterId)
        {
            return Exports.FirstOrDefault(export => export.CharacterId == characterId).Name;
        }

        //With an .iggyted the game installs only the .iggyted entries
        public IggyTextureEntry GetTexture(int bitmapId)
        {
            if (Ted != null)
                return Ted.Entries.Where(entry => entry.TextureId == bitmapId).Select(GetTedTexture).FirstOrDefault(entry => !entry.IsNull());

            return Textures?.Entries.FirstOrDefault(entry => entry.TextureId == bitmapId && !entry.IsNull());
        }

        /// <summary>Timeline commands by owner: ROOT_TIMELINE or the character ID of a sprite.</summary>
        public List<IggyTimelineCommand> GetTimeline(int ownerId)
        {
            if (ownerId == ROOT_TIMELINE)
                return RootTimeline;

            return GetRecord(ownerId) is IggySprite sprite ? sprite.Commands : throw new ArgumentException($"IggyDocument: record {ownerId} is not a sprite.");
        }

        public void RaiseChanged()
        {
            Unsaved = true;
            Changed?.Invoke(this, EventArgs.Empty);
        }

        //Lowest free dictionary slot. Save grows the dictionary when the ID is past its end.
        public int GetFreeId()
        {
            int id = 1;

            while (Records.ContainsKey(id))
                id++;

            if (id > ushort.MaxValue)
                throw new InvalidOperationException("IggyDocument: no free character ID left (IDs are 16-bit).");

            return id;
        }

        //Called by the undo system (UndoActionDelegate) by name
        public void AddRecord(IggyRecord record) => Records[record.CharacterId] = record;

        public void RemoveRecord(IggyRecord record) => Records.Remove(record.CharacterId);

        public void CreateTextures()
        {
            Textures = new IggyTextureFile();
            TexturePath = Source.Combine(folder, name + ".iggytex");
        }

        /// <summary>The movie, .iggytex and .iggyted with every edit, as Save would write them, for the game preview. Nothing is written to disk.</summary>
        public (byte[] Iggy, byte[] Tex, byte[] Ted) GetEditedBytes()
        {
            ApplyEdits();
            var (textureBytes, tedBytes) = GetTextureBytes();
            return (file.SaveToBytes(), textureBytes, tedBytes);
        }

        //Unchanged texture files are copied byte for byte
        public (byte[] Tex, byte[] Ted) GetTextureBytes()
        {
            return (TexturesChanged ? Textures?.SaveToBytes() : TexturePath != null ? Source.Read(TexturePath) : null,
                    TexturesChanged ? Ted?.SaveToBytes() : TedPath != null ? Source.Read(TedPath) : null);
        }

        /// <param name="layout">Another pointer size converts the movie for the other game (Bits32 for XV1, Bits64 for XV2). Null keeps it.</param>
        public void Save(string moviePath, IggyLayout layout = null)
        {
            string targetFolder = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(moviePath));
            var (textureBytes, tedBytes) = GetTextureBytes();
            string textureFile = TexturePath != null ? System.IO.Path.GetFileName(TexturePath) : null;
            var languageTextures = TexturesChanged ? GetOtherLanguageTextures() : new List<(string File, byte[] Bytes)>();

            ApplyEdits();
            File.WriteAllBytes(moviePath, (layout == null || layout == Movie.Layout ? file : file.ConvertTo(layout)).SaveToBytes());

            Path = moviePath;
            Source = MovieSource.Disk;
            folder = targetFolder;
            TexturePath = textureBytes != null ? System.IO.Path.Combine(targetFolder, textureFile) : null;
            TedPath = tedBytes != null ? System.IO.Path.Combine(targetFolder, name + ".iggyted") : null;

            if (textureBytes != null)
                File.WriteAllBytes(TexturePath, textureBytes);
            if (tedBytes != null)
                File.WriteAllBytes(TedPath, tedBytes);

            foreach (var languageTexture in languageTextures)
                File.WriteAllBytes(System.IO.Path.Combine(targetFolder, languageTexture.File), languageTexture.Bytes);

            Unsaved = false;
        }

        //The movie is written again from the edited parts, so running it again writes the same bytes
        private void ApplyEdits()
        {
            IggyMovieParts parts = Movie.ReadParts();
            List<IggyExport> oldExports = parts.Exports;

            parts.Records = Records.Values.OrderBy(record => record.CharacterId).ToList();
            parts.RootTimeline = RootTimeline;
            parts.Exports = Exports.Select(export => oldExports.FirstOrDefault(old => old.Name == export.Name && old.CharacterId == export.CharacterId)
                ?? new IggyExport() { Name = export.Name, CharacterId = export.CharacterId }).ToList();

            while (parts.Records.Count > 0 && parts.Records[parts.Records.Count - 1].CharacterId >= parts.DictionarySize)
                parts.DictionarySize = Math.Max(1, parts.DictionarySize * 2);

            if (AbcChanged)
                parts.SetAbc(Abc.Write());

            Movie.Save(parts);
        }

        /// <summary>What the movie, with its edits, uses that the game does not provide. Empty when it converts cleanly.</summary>
        public List<string> FindProblems(Version game)
        {
            ApplyEdits();
            return IggyGameSupport.FindProblems(file, new[] { Textures, Ted }, game);
        }

        /// <summary>
        /// The game loads name_language.iggytex for its language. A texture added in the loaded file is added to the other
        /// language files of the movie too, else the bitmap has no texture in those languages. A replaced texture changes
        /// only the loaded file, because language files hold different pictures for the same ID.
        /// </summary>
        private List<(string File, byte[] Bytes)> GetOtherLanguageTextures()
        {
            var result = new List<(string File, byte[] Bytes)>();
            var added = Textures.Entries.Where(entry => ChangedTextures.Contains(entry.TextureId)).ToList();

            if (added.Count == 0)
                return result;

            foreach (string language in Xenoverse2.LanguageSuffixNoExt.Where(HasLanguageTexture))
            {
                string path = GetTexturePath(language);

                if (path == TexturePath)
                    continue;

                IggyTextureFile languageFile = IggyTextureFile.Load(Source.Read(path));
                var missing = added.Where(entry => !languageFile.Entries.Any(old => old.TextureId == entry.TextureId)).ToList();

                if (missing.Count == 0)
                    continue;

                foreach (IggyTextureEntry entry in missing)
                    languageFile.AddTexture(entry.TextureId, entry.Data);

                result.Add((System.IO.Path.GetFileName(path), languageFile.SaveToBytes()));
            }

            return result;
        }
    }

    /// <summary>
    /// Where a movie, its libraries and its textures are read from: files on disk, or the game data (loose data folder first,
    /// then the CPKs, or the CPKs only). Xenoverse 2 data goes through the FileManager the other LB tools use. Xenoverse 1
    /// data goes through its own reader, with the cpks in the game folder and the patch cpks first.
    /// </summary>
    public class MovieSource
    {
        public bool FromGame { get; }
        public bool OnlyFromCpk { get; }
        public Version Game { get; }

        public static readonly MovieSource Disk = new MovieSource(false, false);
        private const string GAME_MOVIE_FOLDER = "ui/iggy";
        private const string GAME_SYSTEM_FOLDER = "system/iggy";
        private static readonly string[] Xv1CpkLoadOrder = { "datap3.cpk", "datap2.cpk", "datap1.cpk", "data2.cpk", "data.cpk" };
        private static Xv2FileIO xv1Files;

        public MovieSource(bool fromGame, bool onlyFromCpk, Version game = Version.XV2)
        {
            FromGame = fromGame;
            OnlyFromCpk = onlyFromCpk;
            Game = game;
        }

        public static bool IsXv1Directory(string folder)
        {
            return !string.IsNullOrWhiteSpace(folder) && File.Exists(System.IO.Path.Combine(folder, "DBXV.exe")) && File.Exists(System.IO.Path.Combine(folder, "data.cpk"));
        }

        //FileManager.Exists starts the XV2 CPK reader on first use, so it runs before FileIO is used
        private Xv2FileIO GetFiles()
        {
            switch (Game)
            {
                case Version.XV1:
                    string folder = SettingsManager.Instance.Settings.IggyEditor_Xv1Directory;

                    if (xv1Files?.GameDir == folder)
                        return xv1Files;

                    if (!IsXv1Directory(folder))
                        throw new FileNotFoundException($"The Xenoverse 1 folder is not set or has no DBXV.exe and data.cpk: \"{folder}\".");

                    xv1Files = new Xv2FileIO(folder, false, Xv1CpkLoadOrder, folder);
                    return xv1Files;
                default:
                    FileManager.Instance.Exists(GAME_MOVIE_FOLDER);
                    return FileManager.Instance.FileIO;
            }
        }

        /// <exception cref="FileNotFoundException">The game directory in the settings is not valid.</exception>
        public static List<string> GetGameMovies(Version game)
        {
            Xv2FileIO files = new MovieSource(true, false, game).GetFiles();

            //A movie that is both loose and in a CPK is listed twice by GetFilesInDirectory
            return new[] { GAME_MOVIE_FOLDER, GAME_SYSTEM_FOLDER }
                .SelectMany(folder => files.GetFilesInDirectory(folder, ".iggy"))
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(path => path, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public string Describe(string path) => !FromGame ? path : $"{Game} data/{path} ({(OnlyFromCpk ? "CPK only" : "game")})";

        public byte[] Read(string path) => FromGame ? GetFiles().GetFileFromGame(path, true, OnlyFromCpk) : File.ReadAllBytes(path);

        public bool Exists(string path)
        {
            if (!FromGame)
                return File.Exists(path);

            Xv2FileIO files = GetFiles();
            return files.FileExists(path) && (!OnlyFromCpk || files.FileExistsInCpk(path));
        }

        //Game paths are relative to the data folder and use '/'
        public string GetFolder(string path) => FromGame ? path.Substring(0, Math.Max(0, path.LastIndexOf('/'))) : System.IO.Path.GetDirectoryName(path);

        public string Combine(string folderPath, string file) => FromGame ? $"{folderPath}/{file}" : System.IO.Path.Combine(folderPath, file);

        public string GetKey(string path) => FromGame ? path : System.IO.Path.GetFullPath(path);

        /// <summary>
        /// The file the game loads for an import such as ../../../msg/sysfont01.swf: the language file of a font library,
        /// else the default file, next to the movie (data/ui/iggy) or in data/system/iggy. Null when none exists.
        /// </summary>
        public string FindLibrary(string movieFolder, string importPath, string language)
        {
            string name = System.IO.Path.GetFileNameWithoutExtension(importPath);
            string systemFolder = FromGame ? GAME_SYSTEM_FOLDER : System.IO.Path.GetFullPath(System.IO.Path.Combine(movieFolder, "..", "..", "system", "iggy"));
            string[] folders = { movieFolder, systemFolder };

            return new[] { GetLibraryFile(name, language), GetLibraryFile(name, null) }
                .SelectMany(file => folders.Select(folder => Combine(folder, file)))
                .FirstOrDefault(Exists);
        }

        public static bool HasLanguageFiles(string importPath)
        {
            string name = System.IO.Path.GetFileNameWithoutExtension(importPath);
            return GetLibraryFile(name, "kr") != GetLibraryFile(name, null);
        }

        //The game picks the font files by language. Korean, Traditional Chinese, Simplified Chinese, and Polish and Russian (cyex) have their own.
        private static string GetLibraryFile(string name, string language)
        {
            string suffix = language switch
            {
                "kr" => "_kr",
                "tw" => "_tw",
                "zh" => "_zh",
                "pl" or "ru" => "_cyex",
                _ => ""
            };

            switch (name)
            {
                case "sysfont01":
                    return $"sysfont01_ab{suffix}.iggy";
                case "sysfont03":
                    return $"sysfont03{suffix}.iggy";
                default:
                    return name + ".iggy";
            }
        }
    }
}
