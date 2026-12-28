using System.Text.Json;
using System.Text.RegularExpressions;

namespace PhotoRelay;

// Only the last, atomic rename makes a submission available. Passive receipts
// live separately so that a new chat cannot inadvertently collect one.
internal static class Inbox
{
    const string Schema = "photo-relay/2";
    static string Box => Path.Combine(Paths.Folder, "收件箱");
    static string Store(bool waiting) => waiting ? Path.Combine(Box, "对话") : Box;
    static string Receipt(string id, bool waiting) => Path.Combine(Store(waiting), id + ".json");
    static string Ack(string id) => Path.Combine(Box, id + ".read");
    sealed record Entry(string schema, string id, DateTimeOffset createdAt, string origin,
        string original, string? marked, string? layer, string note)
    {
        // Always derive these from the validated vector layer. Do not duplicate
        // user text in the receipt or trust an extra field added to a manifest.
        [System.Text.Json.Serialization.JsonIgnore]
        public List<Caption> Labels { get; } = [];
        [System.Text.Json.Serialization.JsonIgnore]
        public List<MarkRegion> Regions { get; } = [];
    }
    sealed record Caption(int number, string kind, string label);
    sealed record MarkRegion(int number, string kind, string color, double[] bounds, double[]? tip);

    static bool Id(string? id) => id is { Length: 32 } && id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    static void Check(string path, bool directory = false)
    {
        var flags = File.GetAttributes(path);
        if (flags.HasFlag(FileAttributes.ReparsePoint) || flags.HasFlag(FileAttributes.Directory) != directory)
            throw new IOException("照片或收件箱路径无效。");
    }

    static void Validate(Entry e, string id, bool waiting)
    {
        if (e.schema != Schema || !Id(id) || id != e.id || e.origin != (waiting ? "wait" : "push") ||
            e.note is not { Length: <= 2000 } || e.original == null ||
            !Regex.IsMatch(e.original, @"\A照片_[0-9]{8}_[0-9]{6}_[0-9]{3}_" + id + @"\.jpg\z") ||
            e.marked != null && e.marked != "标注/" + e.original ||
            e.layer != null && e.layer != "标注/" + Path.ChangeExtension(e.original, ".json") ||
            e.layer == null && (e.marked != null || e.note.Length != 0))
            throw new InvalidDataException("无效的照片记录。");
        Check(Paths.Folder, true);
        var photo = Path.Combine(Paths.Folder, e.original);
        Check(photo);
        if (new FileInfo(photo).Length == 0) throw new InvalidDataException();
        if (e.layer != null)
        {
            Check(Path.Combine(Paths.Folder, "标注"), true);
            string layer = Full(e.layer)!;
            Check(layer);
            if (new FileInfo(layer).Length is 0 or > 2097152) throw new InvalidDataException();
            if (e.marked != null)
            {
                string preview = Full(e.marked)!;
                Check(preview);
                if (new FileInfo(preview).Length == 0) throw new InvalidDataException();
            }
        }
    }

    static string? Full(string? relative) => relative == null ? null :
        Path.GetFullPath(Path.Combine(Paths.Folder, relative));

    public static void Commit(string id, string originalPath, string? markedPath,
        string? layerPath, string note, bool waiting)
    {
        static string? Relative(string? path) => path == null ? null :
            Path.GetRelativePath(Paths.Folder, path).Replace('\\','/');
        var e = new Entry(Schema, id, DateTimeOffset.UtcNow, waiting ? "wait" : "push",
            Relative(originalPath)!, Relative(markedPath), Relative(layerPath), note);
        Validate(e, id, waiting);
        Directory.CreateDirectory(Box);
        Check(Box, true);
        if (waiting) { Directory.CreateDirectory(Store(true)); Check(Store(true), true); }
        string ready = Receipt(id, waiting);
        string tmp = ready + ".part";
        var file = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (file) { JsonSerializer.Serialize(file, e, Program.Json); file.Flush(true); }
            File.Move(tmp, ready);
        }
        catch { File.Delete(tmp); throw; }
    }

    static Entry Load(string id, bool waiting)
    {
        if (!Id(id)) throw new InvalidDataException();
        Check(Paths.Folder, true);
        Check(Box, true);
        if (waiting) Check(Store(true), true);
        string record = Receipt(id, waiting);
        Check(record);
        if (new FileInfo(record).Length > 32768) throw new InvalidDataException();
        var e = JsonSerializer.Deserialize<Entry>(File.ReadAllBytes(record)) ?? throw new InvalidDataException();
        Validate(e, id, waiting);
        if (e.layer != null)
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(Full(e.layer)!));
            var layer = doc.RootElement;
            var marks = Submission.ReadMarks(layer.GetProperty("marks"));
            if (layer.GetProperty("version").GetInt32() != 1 || layer.GetProperty("id").GetString() != id ||
                layer.GetProperty("original").GetString() != e.original || layer.GetProperty("note").GetString() != e.note ||
                layer.GetProperty("coordinates").GetString() != "normalized-top-left" ||
                (marks.Length > 0) != (e.marked != null))
                throw new InvalidDataException();
            int number = 0;
            foreach (var mark in marks)
            {
                ++number;
                if (mark.Label != null) e.Labels.Add(new Caption(number, mark.Kind, mark.Label));
                // Keep the location for unlabelled shapes too. A gap in the
                // captions must never shift a later caption onto another mark.
                var pts = mark.Points;
                double[] bounds = [pts.Min(p => p[0]), pts.Min(p => p[1]), pts.Max(p => p[0]), pts.Max(p => p[1])];
                e.Regions.Add(new MarkRegion(number, mark.Kind, mark.Color, bounds, mark.Kind == "arrow" ? pts[^1] : null));
            }
        }
        return e;
    }

    static object Received(Entry e) => new { status="received", e.id, e.createdAt, e.origin,
        path=Full(e.original), markedPath=Full(e.marked), layerPath=Full(e.layer), e.note, labels=e.Labels, regions=e.Regions };

    public static object ForWait(string path)
    {
        string id = Path.GetFileNameWithoutExtension(path).Split('_')[^1];
        var e = Load(id, true);
        if (Full(e.original) != path) throw new InvalidDataException();
        return Received(e);
    }

    static object Command(string[] args)
    {
        string cmd = args[0];
        string? prefix = args.Length == 2 ? args[1].ToLowerInvariant() : null;
        if (args.Length > 2 || (cmd == "--inbox" && prefix != null) || (cmd == "--ack" && prefix == null) ||
            (prefix != null && (prefix.Length is not (8 or 32) || !prefix.All(Uri.IsHexDigit))))
            return new { status="invalid" };

        List<object> items = [];
        string? chosen = null;
        int count = 0;
        if (Directory.Exists(Box))
        {
            Check(Paths.Folder, true);
            Check(Box, true);
            foreach (var file in Directory.EnumerateFiles(Box, (prefix ?? "") + "*.json"))
            {
                var id = Path.GetFileNameWithoutExtension(file);
                if (!Id(id) || (prefix != null && !id.StartsWith(prefix, StringComparison.Ordinal)) ||
                    (prefix == null && File.Exists(Ack(id)))) continue;
                // Count damaged/unavailable receipts too. Never substitute a different
                // photo when the expected one has been moved away.
                chosen = id;
                count++;
                if (items.Count < 100)
                {
                    Check(file);
                    items.Add(new {id, shortId=id[..8], createdAt=File.GetLastWriteTimeUtc(file)});
                }
            }
        }
        if (cmd == "--inbox" || count > 1)
            return new {status=cmd=="--inbox" ? "inbox" : "multiple", count, items};
        if (chosen == null) return new {status="empty"};
        var entry = Load(chosen, false);
        if (cmd != "--ack") return Received(entry);
        if (!File.Exists(Ack(chosen)))
        {
            try { using var marker = File.Open(Ack(chosen), FileMode.CreateNew, FileAccess.Write, FileShare.None); }
            catch (IOException) when (File.Exists(Ack(chosen))) { }
        }
        return new {status="acknowledged", id=chosen};
    }

    public static int Run(string[] args)
    {
        try { Console.WriteLine(JsonSerializer.Serialize(Command(args), Program.Json)); return 0; }
        catch (Exception) { Console.WriteLine("{\"status\":\"unavailable\"}"); return 3; }
    }
}
