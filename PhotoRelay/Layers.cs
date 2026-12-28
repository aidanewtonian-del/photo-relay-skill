using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PhotoRelay;

// The clean JPEG is authoritative. This independent vector layer is normalized
// to that JPEG's upright dimensions, never to the dimensions of a phone screen.
internal sealed record Mark(string Kind, string Color, double Width, double[][] Points,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Label = null);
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
            !ValidMarks(edit.Marks)) return null;
        return edit;
    }

    // Apply the same validation to a previously saved layer as a new upload.
    public static Mark[] ReadMarks(JsonElement element)
    {
        var marks = element.Deserialize<Mark[]>(Wire);
        if (!ValidMarks(marks)) throw new InvalidDataException("标注数据无效。");
        return marks!;
    }

    private static bool ValidMarks(Mark[]? marks)
    {
        if (marks is not { Length: <= 80 }) return false;
        int total = 0;
        for (int i = 0; i < marks.Length; i++)
        {
            var mark = marks[i];
            if (mark == null || mark.Kind is not ("pen" or "ellipse" or "rect" or "arrow") ||
                mark.Color is not { Length: 7 } color || color[0] != '#' || !color.Skip(1).All(Uri.IsHexDigit) ||
                !double.IsFinite(mark.Width) || mark.Width is < .001 or > .04 ||
                mark.Points is not { Length: >= 1 and <= 1500 } points ||
                (mark.Kind != "pen" && points.Length != 2) || (total += points.Length) > 8000)
                return false;
            foreach (var xy in points)
                if (xy is not { Length: 2 } || xy.Any(v => !double.IsFinite(v) || v is < 0 or > 1)) return false;
            if (mark.Label is { } label)
            {
                if (label.Length > 80 || label.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029')) return false;
                if (string.IsNullOrWhiteSpace(label)) marks[i] = mark with { Label = null };
            }
        }
        return true;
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
    private readonly string? markedPath, layerPath, descriptionPath;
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
        if (!string.IsNullOrWhiteSpace(note) || marks.Any(m => m.Label != null))
            descriptionPath = Path.Combine(subfolder.FullName, stem + ".txt");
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
                    DrawNumbers(graphics, image.Size, ct);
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
            if (descriptionPath != null)
            {
                await using var description = Stage(descriptionPath);
                await description.WriteAsync(Encoding.UTF8.GetBytes(Description()), ct);
            }
        }
        await using var clean = Stage(OriginalPath);
        await clean.WriteAsync(data, ct);
    }

    // Mark numbers are their one-based array positions in every representation.
    private string Description()
    {
        var text = new StringBuilder().Append("原图  ").AppendLine(Name);
        if (!string.IsNullOrWhiteSpace(note))
            text.AppendLine().AppendLine("整图备注").AppendLine(note);
        if (marks.Length > 0) text.AppendLine().AppendLine("标注说明");
        for (int i = 0; i < marks.Length; i++)
        {
            var mark = marks[i];
            string shape = mark.Kind switch { "rect" => "方框", "ellipse" => "圆圈", "arrow" => "箭头", _ => "画笔" };
            text.Append(i + 1).Append(". ").Append(shape).Append("  ").Append(mark.Color);
            if (mark.Label != null) text.Append("  ").Append(mark.Label);
            text.AppendLine();
        }
        return text.ToString();
    }

    private static Color Ink(Mark mark)
    {
        int rgb = int.Parse(mark.Color.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        return Color.FromArgb(rgb >> 16, (rgb >> 8) & 255, rgb & 255);
    }

    private static PointF Anchor(Size image, Mark mark)
    {
        double x = mark.Points[0][0], y = mark.Points[0][1];
        if (mark.Kind is "rect" or "ellipse")
        {
            // Anchor to the top centre, so neighbouring boxes never appear
            // to share a badge in the narrow space between them.
            double u = mark.Points[1][0], v = mark.Points[1][1];
            x = (x + u) / 2;
            y = Math.Min(y, v);
        }
        return new PointF((float)x * (image.Width - 1), (float)y * (image.Height - 1));
    }

    // Search outwards from the anchor, starting opposite the stroke. If a
    // cluster is too dense, choose the position with the greatest clearance.
    private static PointF Place(Size image, Mark mark, PointF anchor, float radius,
        PointF[] anchors, List<PointF> occupied)
    {
        float start = -MathF.PI / 2;
        if (mark.Kind is "pen" or "arrow" && mark.Points.Length > 1)
        {
            var a = mark.Points[0];
            var b = mark.Points[1];
            start = MathF.Atan2((float)(a[1] - b[1]) * image.Height, (float)(a[0] - b[0]) * image.Width);
        }
        static float Gap(PointF a, PointF b) => (a.X-b.X)*(a.X-b.X) + (a.Y-b.Y)*(a.Y-b.Y);
        PointF best = anchor;
        float mostSpace = -1;
        float margin = radius * 1.08f;
        for (int ring = 0; ring < 5; ring++)
        {
            float offset = radius * (1.36f + 2.2f * ring);
            for (int i = 0; i < 12; i++)
            {
                float angle = start + ((i % 2 == 0 ? -i : i + 1) / 2) * MathF.PI / 6;
                var center = new PointF(
                    Math.Clamp(anchor.X + offset * MathF.Cos(angle), margin, image.Width - margin),
                    Math.Clamp(anchor.Y + offset * MathF.Sin(angle), margin, image.Height - margin));
                float space = float.PositiveInfinity;
                foreach (var p in anchors) space = Math.Min(space, Gap(center, p));
                foreach (var p in occupied) space = Math.Min(space, Gap(center, p) / 3.24f);
                if (space >= radius * radius * 1.44f) return center;
                if (space > mostSpace) { mostSpace = space; best = center; }
            }
        }
        return best;
    }

    // Only one-based indices appear in this preview. Label text belongs solely
    // in JSON and TXT, so even edits to a long description never cover the photo.
    private void DrawNumbers(Graphics g, Size image, CancellationToken ct)
    {
        float side = Math.Min(image.Width, image.Height);
        float radius = Math.Min(side / 4, Math.Clamp(side * .026f, 11f, 60f));
        var anchors = marks.Select(m => Anchor(image, m)).ToArray();
        List<PointF> centers = [];
        for (int i = 0; i < marks.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            var center = Place(image, marks[i], anchors[i], radius, anchors, centers);
            centers.Add(center);
            using var line = new Pen(Ink(marks[i]), Math.Max(1, radius * .14f));
            g.DrawLine(line, anchors[i], center);
        }

        using var single = new Font("Segoe UI", radius * 1.28f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var pair = new Font("Segoe UI", radius * 1.02f, FontStyle.Bold, GraphicsUnit.Pixel);
        using var format = new StringFormat(StringFormatFlags.NoWrap)
            { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        using var background = new SolidBrush(Color.FromArgb(14, 23, 40));
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        for (int i = 0; i < marks.Length; i++)
        {
            var p = centers[i];
            var circle = new RectangleF(p.X - radius, p.Y - radius, radius * 2, radius * 2);
            using var ring = new Pen(Ink(marks[i]), radius * .14f);
            g.FillEllipse(background, circle);
            g.DrawEllipse(ring, circle);
            g.DrawString((i + 1).ToString(CultureInfo.InvariantCulture), i < 9 ? single : pair, Brushes.White, p, format);
        }
    }

    private static void Draw(Graphics g, Size image, Mark mark)
    {
        float scale = Math.Min(image.Width, image.Height);
        float width = Math.Max(1f, (float)mark.Width * scale);
        var color = Ink(mark);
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
