using System.Buffers.Binary;
using System.Drawing;
using System.Drawing.Imaging;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace PhotoRelay;

/// <summary>One local HTTP listener. A ticket authorizes exactly one successful commit.</summary>
public sealed class Receiver : IDisposable
{
    private const int MaxBytes = 12 * 1024 * 1024;
    private readonly object gate = new();
    private readonly string folder;
    private readonly byte[] secret;
    private readonly byte[] page;
    private readonly string? hostName;
    private readonly SemaphoreSlim uploads = new(2);
    private const int MaxEditBytes = 512 * 1024;
    private const long DraftLifetimeMs = 8 * 60 * 1000;
    private sealed record Draft(string Id, string Digest, byte[] Data, long Expires);
    private sealed record Delivery(string Id, string Name, bool Waiting, bool Ok = true, string Message = "照片已送达。");
    private sealed record Receipt(string Key, string Digest, Delivery Response, long Expires);
    private readonly Dictionary<string, Draft> drafts = new();
    private readonly Dictionary<string, Receipt> receipts = new();
    private readonly System.Threading.Timer cleanup;
    private WebApplication? app;
    private Task? startup;
    private bool disposed, manual;
    private int count;
    private string? lastPath;
    private string ticket = "";
    private TaskCompletionSource<string?>? waiter;
    private CancellationToken waitToken;
    private CancellationTokenSource? waitDeadline;
    private long waitUntil;
    private bool extended;

    public Receiver(string folder, string token, string mobileHtml, bool manual = true, string? hostName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        this.folder = Path.GetFullPath(folder);
        Directory.CreateDirectory(this.folder);
        secret = Encoding.UTF8.GetBytes(token);
        page = Encoding.UTF8.GetBytes(mobileHtml);
        this.manual = manual;
        this.hostName = hostName;
        cleanup = new System.Threading.Timer(_ => { lock (gate) Prune(); }, null, Timeout.Infinite, Timeout.Infinite);
        RotateTicket();
    }

    public event Action? Changed;
    public int Count { get { lock (gate) return count; } }
    public string? LastPath { get { lock (gate) return lastPath; } }
    public bool Waiting { get { lock (gate) return waiter != null; } }
    public bool Editing { get { lock (gate) return drafts.Values.Any(d => d.Expires > Environment.TickCount64); } }
    public bool Manual
    {
        get { lock (gate) return manual; }
        set
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (value == manual) return;
                manual = value;
                if (waiter == null) RotateTicket();
            }
            Notify();
        }
    }

    // The UI may marshal to its own thread. Never make the HTTP response or StopAsync wait for it.
    private void Notify()
    {
        var callback = Changed;
        if (callback == null) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { callback(); }
            catch (InvalidOperationException) { /* Window disposed during shutdown. */ }
        });
    }

    private void RotateTicket()
    {
        drafts.Clear();
        ticket = !disposed && (manual || waiter != null) ? Convert.ToHexString(RandomNumberGenerator.GetBytes(16)) : "";
    }

    // Drafts live in memory and are scoped to the current ticket. Receipts retain
    // only IDs and hashes, so a lost HTTP response can be retried without dispatching twice.
    private void Prune()
    {
        if (disposed) return;
        long now = Environment.TickCount64;
        foreach (var item in drafts.Where(p => p.Value.Expires <= now).ToArray()) drafts.Remove(item.Key);
        foreach (var item in receipts.Where(p => p.Value.Expires <= now).ToArray()) receipts.Remove(item.Key);
        long next = drafts.Values.Select(d => d.Expires).Concat(receipts.Values.Select(r => r.Expires)).DefaultIfEmpty(0).Min();
        cleanup.Change(next > 0 ? Math.Max(1, next - now) : Timeout.Infinite, Timeout.Infinite);
    }

    public Task StartAsync(IPAddress ip, int port)
    {
        if (!PrivateIPv4(ip)) throw new ArgumentException("请选择局域网 IPv4 地址。", nameof(ip));
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (app != null) throw new InvalidOperationException("接收端已经启动。");
            // No appsettings, URL overrides, access logs or file middleware. The URL contains a pairing key.
            var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
            {
                ContentRootPath = AppContext.BaseDirectory,
                Args = []
            });
            builder.Logging.ClearProviders();
            builder.WebHost.UseKestrel(o =>
            {
                o.AddServerHeader = false;
                o.Limits.MaxRequestBodySize = MaxBytes;
                o.Limits.MaxConcurrentConnections = 24;
                o.Limits.MaxRequestHeadersTotalSize = 16 * 1024;
                o.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
                o.Limits.KeepAliveTimeout = TimeSpan.FromSeconds(30);
                o.Listen(ip, port);
            });
            var server = builder.Build();
            server.Run(Handle);
            app = server;
            startup = Task.Run(() => server.StartAsync());
            return startup;
        }
    }

    // Replace only the HTTP listener. Keep the active photo request, cancellation,
    // saved-file count and one-use ticket alive during a Wi-Fi address change.
    public async Task RebindAsync(IPAddress? ip, int port)
    {
        WebApplication? previous;
        Task? start;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            previous=app;
            start=startup;
            app=null;
            startup=null;
        }
        if(previous!=null && start!=null) await StopServer(previous,start).ConfigureAwait(false);
        if(ip!=null) await StartAsync(ip,port).ConfigureAwait(false);
    }

    public Task<string?> WaitAsync(TimeSpan timeout, CancellationToken ct)
    {
        if (timeout <= TimeSpan.Zero || ct.IsCancellationRequested)
            return Task.FromResult<string?>(null);
        var request = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationTokenSource deadline;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (waiter != null) throw new InvalidOperationException("已有一个对话正在等照片。");
            deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(timeout);
            waitToken = deadline.Token;
            waitDeadline = deadline;
            waitUntil = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
            extended = false;
            waiter = request;
            RotateTicket(); // Any photo picker opened before this request now holds a stale ticket.
        }
        Notify();
        return AwaitResult();

        async Task<string?> AwaitResult()
        {
            using (deadline)
            using (deadline.Token.Register(() => EndWait(request)))
                return await request.Task.ConfigureAwait(false);
        }
    }

    public void CancelWait() => EndWait(null);

    private void EndWait(TaskCompletionSource<string?>? expected)
    {
        TaskCompletionSource<string?>? pending;
        lock (gate)
        {
            if (waiter == null || (expected != null && waiter != expected)) return;
            pending = waiter;
            waiter = null;
            waitToken = default;
            waitDeadline = null;
            RotateTicket();
        }
        pending.TrySetResult(null);
        Notify();
    }

    private static bool PrivateIPv4(IPAddress? address)
    {
        if (address == null) return false;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var bytes = address.GetAddressBytes();
        return bytes.Length == 4 && (bytes[0] is 10 or 127
            || (bytes[0] == 172 && bytes[1] is >= 16 and <= 31)
            || (bytes[0] == 192 && bytes[1] == 168));
    }

    private bool LocalRequest(HttpContext ctx)
    {
        var conn = ctx.Connection;
        var req = ctx.Request;
        if (!PrivateIPv4(conn.RemoteIpAddress) || conn.LocalIpAddress == null) return false;
        var suffix = conn.LocalPort == 80 ? "" : ":" + conn.LocalPort;
        var host = req.Host.Value;
        if (host != conn.LocalIpAddress + suffix &&
            (hostName == null || !string.Equals(host, hostName + suffix, StringComparison.OrdinalIgnoreCase))) return false;
        if (req.Headers.TryGetValue("Origin", out var origin) &&
            !string.Equals(origin.ToString(), "http://" + host, StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    private static Task Error(HttpContext ctx, int status, string message, string messageEn)
    {
        ctx.Response.StatusCode = status;
        return ctx.Response.WriteAsJsonAsync(new { ok = false, name = "", message, messageEn, waiting = false });
    }

    private static Task Expired(HttpContext ctx) => Error(ctx, 409, "这次拍照请求已结束或照片已收到，请查看电脑。",
        "This request has ended or the photo was received. Check your PC.");

    private async Task Handle(HttpContext ctx)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        res.Headers.CacheControl = "no-store";
        res.Headers["Referrer-Policy"] = "no-referrer";
        res.Headers["X-Content-Type-Options"] = "nosniff";
        res.Headers["X-Frame-Options"] = "DENY";
        res.Headers["Content-Security-Policy"] = "default-src 'none'; base-uri 'none'; frame-ancestors 'none'; form-action 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src 'self' data: blob:; connect-src 'self'";
        try
        {
            if (!LocalRequest(ctx))
            {
                await Error(ctx, 403, "请用电脑显示的固定地址或临时 IP 地址访问。",
                    "Use the permanent link or temporary IP address shown on the PC.");
                return;
            }
            var path = req.Path.Value;
            if (HttpMethods.IsGet(req.Method) && path is "/" or "/icon.png")
            {
                var bytes = path == "/" ? page : Assets.IconPng;
                res.ContentType = path == "/" ? "text/html; charset=utf-8" : "image/png";
                res.ContentLength = bytes.Length;
                await res.Body.WriteAsync(bytes, ctx.RequestAborted);
                return;
            }
            if (!CryptographicOperations.FixedTimeEquals(secret, Encoding.UTF8.GetBytes(req.Headers["X-Session"].ToString())))
            {
                await Error(ctx, 403, "配对信息无效，请重新扫描电脑上的二维码。",
                    "Pairing is invalid. Scan the QR code on your PC again.");
                return;
            }
            if (HttpMethods.IsGet(req.Method) && path == "/state")
            {
                object state;
                lock (gate)
                    state = new { ready = ticket.Length > 0, ticket, waiting = waiter != null, count, fixedHost=hostName,
                        mode = waiter != null ? "wait" : manual ? "manual" : "paused" };
                await res.WriteAsJsonAsync(state);
            }
            else if (HttpMethods.IsPost(req.Method) && path is "/photo" or "/draft" or "/finish" or "/cancel")
            {
                if (!uploads.Wait(0))
                {
                    await Error(ctx, 429, "正在接收其他照片，请稍后重试。",
                        "Another upload is in progress. Please try again shortly.");
                    return;
                }
                try { await Receive(ctx, path); }
                finally { uploads.Release(); }
            }
            else await Error(ctx, 404, "找不到页面。",
                "Page not found.");
        }
        catch (Exception) when (ctx.RequestAborted.IsCancellationRequested) { }
        catch (Microsoft.AspNetCore.Http.BadHttpRequestException ex) when (!res.HasStarted)
        {
            await Error(ctx, ex.StatusCode, "上传请求有误，请重新拍照。",
                "Invalid upload. Please retake the photo.");
        }
        catch (Exception) when (!res.HasStarted)
        {
            await Error(ctx, 500, "照片未能保存，请检查电脑的存储空间和照片文件夹权限。",
                "Could not save the photo. Check disk space and photo folder permissions on the PC.");
        }
    }

    private bool Matches(string supplied) => !disposed && !waitToken.IsCancellationRequested
        && supplied.Length > 0 && supplied == ticket;

    private async Task Receive(HttpContext ctx, string path)
    {
        var req = ctx.Request;
        var supplied = req.Headers["X-Ticket"].ToString();
        var sendId = req.Headers["X-Send-Id"].ToString();
        if (path == "/photo" && sendId.Length > 0 && (sendId.Length != 32 || !sendId.All(Uri.IsHexDigit)))
        {
            await Error(ctx, 400, "发送编号有误，请重新拍摄。",
                "Invalid upload ID. Please retake the photo.");
            return;
        }
        bool image = path is "/photo" or "/draft";
        string retryKey = path == "/finish" ? "edit" : path == "/photo" ? sendId : "";
        bool valid;
        lock (gate)
        {
            Prune();
            valid = Matches(supplied) || (retryKey.Length > 0 &&
                receipts.TryGetValue(supplied, out var old) && old.Key == retryKey);
        }
        if (!valid) { await Expired(ctx); return; }
        if (!(image ? string.Equals(req.ContentType, "image/jpeg", StringComparison.OrdinalIgnoreCase) : req.HasJsonContentType()) ||
            req.Headers.ContainsKey("Content-Encoding"))
        {
            await Error(ctx, 415, image ? "请上传 JPEG 照片。" : "请使用 JSON 格式发送标注。",
                image ? "Choose a JPEG photo." : "Send annotations in JSON format.");
            return;
        }
        if (req.ContentLength is not long length || length < 1 || length > (image ? MaxBytes : MaxEditBytes))
        {
            await Error(ctx, 413, image ? "照片不能为空或超过 12 MB。" : "标注数据为空或过大，请减少笔画。",
                image ? "Choose a nonempty photo up to 12 MiB." : "Annotation data is empty or too large. Try fewer marks.");
            return;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(45));
        var bytes = new byte[(int)length];
        try { await req.Body.ReadExactlyAsync(bytes, deadline.Token); }
        catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
        {
            await Error(ctx, 408, "传输超时，请检查无线网络。",
                "Upload timed out. Check Wi-Fi and try again.");
            return;
        }
        string digest = Convert.ToHexString(SHA256.HashData(bytes));
        lock (gate) valid = Matches(supplied);
        if (!valid)
        {
            await ReplayOrExpire(ctx, supplied, retryKey, digest);
            return;
        }
        if (image && !IsPhoto(bytes))
        {
            await Error(ctx, 422, "无法读取这张照片，图片可能已损坏或尺寸过大。",
                "Could not read this photo. It may be damaged or too large.");
            return;
        }

        if (path == "/draft")
        {
            await StageDraft(ctx, supplied, digest, bytes);
            return;
        }

        Submission? edit = null;
        Draft? original = null;
        if (!image)
        {
            bool cancel = path == "/cancel";
            edit = Submission.Parse(bytes, cancel);
            if (edit == null)
            {
                await Error(ctx, 422, "请检查标注格式。每个标签限 80 字且不能换行，整图备注限 2000 字。",
                    "Check the annotations. Use a single line of up to 80 characters per label and up to 2,000 for the note.");
                return;
            }
            lock (gate)
            {
                Prune();
                if (Matches(supplied) && drafts.TryGetValue(edit.DraftId, out original) && cancel)
                    drafts.Remove(edit.DraftId);
            }
            if (original == null)
            {
                await ReplayOrExpire(ctx, supplied, retryKey, digest);
                return;
            }
            if (cancel)
            {
                await ctx.Response.WriteAsJsonAsync(new { ok = true, message = "草稿已取消。" });
                return;
            }
        }

        using var layers = new Layers(folder, edit);
        await layers.PrepareAsync(original?.Data ?? bytes, deadline.Token);
        TaskCompletionSource<string?>? completed = null;
        Delivery? delivery = null;
        lock (gate)
        {
            Prune();
            if (Matches(supplied) && !deadline.IsCancellationRequested &&
                (original == null || drafts.GetValueOrDefault(original.Id) == original))
            {
                completed = waiter;
                layers.Commit(completed != null);
                delivery = new Delivery(layers.Id, layers.Name, completed != null);
                lastPath = layers.OriginalPath;
                count++;
                waiter = null;
                waitToken = default;
                waitDeadline = null;
                RotateTicket();
                if (retryKey.Length > 0)
                {
                    if (receipts.Count >= 64) receipts.Remove(receipts.MinBy(p => p.Value.Expires).Key);
                    receipts[supplied] = new Receipt(retryKey, digest, delivery, Environment.TickCount64 + DraftLifetimeMs);
                    Prune();
                }
            }
        }
        if (delivery == null)
        {
            await ReplayOrExpire(ctx, supplied, retryKey, digest);
            return;
        }
        completed?.TrySetResult(layers.OriginalPath);
        Notify();
        await ctx.Response.WriteAsJsonAsync(delivery);
    }

    private Task ReplayOrExpire(HttpContext ctx, string supplied, string key, string digest)
    {
        Delivery? delivery;
        lock (gate)
        {
            delivery = key.Length > 0 && receipts.TryGetValue(supplied, out var r) &&
                r.Key == key && r.Digest == digest && r.Expires > Environment.TickCount64 ? r.Response : null;
        }
        return delivery == null ? Expired(ctx) : ctx.Response.WriteAsJsonAsync(delivery);
    }

    private Task StageDraft(HttpContext ctx, string supplied, string digest, byte[] data)
    {
        Draft? draft;
        lock (gate)
        {
            Prune();
            if (!Matches(supplied) || ctx.RequestAborted.IsCancellationRequested) return Expired(ctx);
            draft = drafts.Values.FirstOrDefault(d => d.Digest == digest);
            if (draft == null)
            {
                if (drafts.Count >= 3) return Error(ctx, 429, "有多张照片正在编辑，请先完成或取消其中一张。",
                    "Too many drafts are open. Finish or cancel one first.");
                long now = Environment.TickCount64;
                if (waitDeadline != null && !extended)
                {
                    extended = true;
                    if (waitUntil < now + DraftLifetimeMs)
                    {
                        waitDeadline.CancelAfter(TimeSpan.FromMilliseconds(DraftLifetimeMs));
                        waitUntil = now + DraftLifetimeMs;
                    }
                }
                long expires = waiter == null ? now + DraftLifetimeMs : Math.Min(waitUntil, now + DraftLifetimeMs);
                draft = new Draft(Guid.NewGuid().ToString("N"), digest, data, expires);
                drafts.Add(draft.Id, draft);
                Prune();
            }
        }
        return ctx.Response.WriteAsJsonAsync(new
        {
            ok = true, draftId = draft.Id,
            expiresIn = Math.Max(0, (draft.Expires - Environment.TickCount64) / 1000)
        });
    }

    // Check the JPEG frame dimensions *before* GDI+ is allowed to allocate a pixel buffer.
    private static bool IsPhoto(byte[] data)
    {
        if (data.Length < 32 || data[0] != 0xff || data[1] != 0xd8 || data[^2] != 0xff || data[^1] != 0xd9)
            return false;
        int offset = 2, width = 0, height = 0;
        while (offset < data.Length && data[offset] == 0xff)
        {
            while (offset < data.Length && data[offset] == 0xff) offset++;
            if (offset + 3 > data.Length) return false;
            byte tag = data[offset++];
            int size = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset));
            if (size < 2 || offset + size > data.Length) return false;
            if (tag == 0xda) break;
            if (tag is 0xc0 or 0xc1 or 0xc2)
            {
                if (width != 0 || size < 8 || data[offset + 2] != 8) return false;
                height = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset + 3));
                width = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset + 5));
                if (width is < 1 or > 4096 || height is < 1 or > 4096 || width * height > 12_000_000)
                    return false;
            }
            else if (tag is not (0xc4 or 0xdb or 0xdd or 0xfe or (>= 0xe0 and <= 0xef))) return false;
            offset += size;
        }
        if (width == 0 || offset + 1 >= data.Length || data[offset - 1] != 0xda) return false;
        try
        {
            using var input = new MemoryStream(data, false);
            using var image = Image.FromStream(input, false, true);
            return image.RawFormat.Guid == ImageFormat.Jpeg.Guid && image.Width == width && image.Height == height;
        }
        catch (Exception) { return false; }
    }

    public void Dispose()
    {
        WebApplication? server;
        Task? start;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            ticket = "";
            drafts.Clear();
            receipts.Clear();
            cleanup.Dispose();
            server = app;
            start = startup;
        }
        CancelWait();
        if (server == null || start == null) return;
        StopServer(server,start).GetAwaiter().GetResult();
    }

    private static Task StopServer(WebApplication server,Task start) =>
        Task.Run(async () =>
        {
            try
            {
                try { await start; }
                catch { return; } // The start error is reported to StartAsync's caller.
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try { await server.StopAsync(timeout.Token); }
                catch (OperationCanceledException) { }
            }
            finally { await server.DisposeAsync(); }
        });
}
