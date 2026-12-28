using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PhotoRelay;

// The clean JPEG is authoritative. This independent vector layer is normalized
// to that JPEG's upright dimensions, never to the dimensions of a phone screen.
internal sealed record Mark(string Kind, string Color, double Width, double[][] Points);
internal sealed record Submission(string DraftId, string? Note, Mark[]? Marks)
{
    private static readonly JsonSerializerOptions Wire = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8
    };

    public static Submission? Parse(byte[] data, bool cancel)
    {
        Submission? edit;
        try { edit = JsonSerializer.Deserialize<Submission>(data, Wire); }
        catch (JsonException) { return null; }
        if (edit?.DraftId is not { Length: 32 } id || !id.All(Uri.IsHexDigit)) return null;
        if (cancel) return edit;
        if (edit.Note is not { Length: <= 2000 } note ||
            note.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')) ||
            edit.Marks is not { Length: <= 80 } marks) return null;
        int total = 0;
        foreach (var mark in marks)
        {
            if (mark == null || mark.Kind is not ("pen" or "ellipse" or "rect" or "arrow") ||
                mark.Color is not { Length: 7 } color || color[0] != '#' || !color.Skip(1).All(Uri.IsHexDigit) ||
                !double.IsFinite(mark.Width) || mark.Width is < .001 or > .04 ||
                mark.Points is not { Length: >= 1 and <= 1500 } points ||
                (mark.Kind != "pen" && points.Length != 2) || (total += points.Length) > 8000)
                return null;
            foreach (var xy in points)
                if (xy is not { Length: 2 } || xy.Any(v => !double.IsFinite(v) || v is < 0 or > 1)) return null;
        }
        return edit;
    }
}

// Keep staging files on the destination volumes. Only the manifest published by
// Inbox.Commit is a ready signal. Never wake an AI by watching the photo folder.
internal sealed class Layers : IDisposable
{
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true
    };

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string OriginalPath { get; }
    public string Name => Path.GetFileName(OriginalPath);
    private readonly string? markedPath, layerPath;
    private readonly string note;
    private readonly Mark[] marks;
    private readonly List<(string Temporary, string Final)> files = [];
    private int renamed;
    private bool committed;

    public Layers(string folder, Submission? edit)
    {
        note = edit?.Note ?? "";
        marks = edit?.Marks ?? [];
        string stem = "照片_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", CultureInfo.InvariantCulture) + "_" + Id;
        if ((Directory.CreateDirectory(folder).Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("照片文件夹不能是链接。");
        OriginalPath = Path.Combine(folder, stem + ".jpg");
        if (marks.Length == 0 && string.IsNullOrWhiteSpace(note)) { note = ""; return; }
        var subfolder = Directory.CreateDirectory(Path.Combine(folder, "标注"));
        if ((subfolder.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("标注文件夹不能是链接。");
        layerPath = Path.Combine(subfolder.FullName, stem + ".json");
        if (marks.Length > 0) markedPath = Path.Combine(subfolder.FullName, stem + ".jpg");
    }

    private FileStream Stage(string final)
    {
        string temp = final + ".part";
        var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
        files.Add((temp, final));
        return stream;
    }

    public async Task PrepareAsync(byte[] data, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (layerPath != null)
        {
            using var input = new MemoryStream(data, writable: false);
            using var image = Image.FromStream(input, false, true);
            if (markedPath != null)
            {
                using var preview = new Bitmap(image.Width, image.Height, PixelFormat.Format24bppRgb);
                using (var graphics = Graphics.FromImage(preview))
                {
                    graphics.DrawImageUnscaled(image, 0, 0);
                    graphics.SmoothingMode = SmoothingMode.AntiAlias;
                    foreach (var mark in marks)
                    {
                        ct.ThrowIfCancellationRequested();
                        Draw(graphics, image.Size, mark);
                    }
                }
                using var quality = new EncoderParameters(1);
                quality.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 93L);
                using var previewFile = Stage(markedPath);
                preview.Save(previewFile, ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid), quality);
            }
            var document = new
            {
                version = 1, id = Id, original = Name,
                width = image.Width, height = image.Height,
                coordinates = "normalized-top-left", strokeWidth = "fraction-of-shorter-side",
                note, marks
            };
            await using var layer = Stage(layerPath);
            await JsonSerializer.SerializeAsync(layer, document, Json, ct);
        }
        await using var clean = Stage(OriginalPath);
        await clean.WriteAsync(data, ct);
    }

    private static void Draw(Graphics g, Size image, Mark mark)
    {
        float scale = Math.Min(image.Width, image.Height);
        float width = Math.Max(1f, (float)mark.Width * scale);
        int rgb = int.Parse(mark.Color.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        var color = Color.FromArgb(rgb >> 16, (rgb >> 8) & 255, rgb & 255);
        using var pen = new Pen(color, width) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        var pts = mark.Points.Select(p => new PointF((float)p[0] * (image.Width - 1), (float)p[1] * (image.Height - 1))).ToArray();
        var a = pts[0];
        var b = pts[^1];
        if (pts.All(p => p == a))
        {
            using var brush = new SolidBrush(color);
            g.FillEllipse(brush, a.X-width/2, a.Y-width/2, width, width);
            return;
        }
        if (mark.Kind == "pen") { g.DrawLines(pen, pts); return; }
        float dx = b.X - a.X, dy = b.Y - a.Y;
        if (mark.Kind == "arrow")
        {
            g.DrawLine(pen, a, b);
            float angle = MathF.Atan2(dy, dx);
            float head = Math.Min(MathF.Sqrt(dx*dx + dy*dy) * .5f, Math.Max(4f * width, .027f * scale));
            PointF Tail(float angle) => new(b.X-head*MathF.Cos(angle), b.Y-head*MathF.Sin(angle));
            g.DrawLines(pen, new PointF[] { Tail(angle-MathF.PI/6), b, Tail(angle+MathF.PI/6) });
            return;
        }
        if (dx == 0 || dy == 0) { g.DrawLine(pen, a, b); return; }
        var bounds = new RectangleF(Math.Min(a.X,b.X), Math.Min(a.Y,b.Y), Math.Abs(dx), Math.Abs(dy));
        if (mark.Kind == "ellipse") g.DrawEllipse(pen, bounds);
        else g.DrawRectangle(pen, bounds);
    }

    public void Commit(bool waiting)
    {
        foreach (var file in files)
        {
            File.Move(file.Temporary, file.Final);
            renamed++;
        }
        Inbox.Commit(Id, OriginalPath, markedPath, layerPath, note, waiting);
        committed = true;
    }

    public void Dispose()
    {
        if (committed) return;
        for (int i = 0; i < files.Count; ++i)
        {
            try { File.Delete(i < renamed ? files[i].Final : files[i].Temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
