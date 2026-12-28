using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;

namespace PhotoRelay;

// The pipe is local to this user. It never sends the pairing secret or the image over IPC.
internal sealed class Bridge(MainForm form) : IDisposable
{
    readonly CancellationTokenSource end = new();
    public void Run() => _ = Task.Run(Listen);
    public void Dispose() => end.Cancel();
    async Task Listen()
    {
        while (!end.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = new(Paths.Id, PipeDirection.InOut, 12, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.WaitForConnectionAsync(end.Token);
                _ = Serve(pipe);
            }
            catch (Exception) when (end.IsCancellationRequested) { pipe?.Dispose(); return; }
            catch (IOException) { pipe?.Dispose(); await Task.Delay(150); }
        }
    }
    async Task Serve(NamedPipeServerStream pipe)
    {
        using (pipe)
        using (var cancel = CancellationTokenSource.CreateLinkedTokenSource(end.Token))
        {
            try
            {
                using var writer = new StreamWriter(pipe, Program.Utf8, 1024, true){AutoFlush=true};
                using var reader = new StreamReader(pipe, Program.Utf8, false, 1024, true);
                Task Send(object reply) => writer.WriteLineAsync(JsonSerializer.Serialize(reply,Program.Json));
                var cmd = await reader.ReadLineAsync(cancel.Token).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
                if (cmd == "--show") { await form.InvokeAsync(form.BringUp,cancel.Token); await Send(new {status="ok"}); return; }
                if (cmd == "--resident") { await form.InvokeAsync(form.Reside,cancel.Token); await Send(new {status="ok"}); return; }
                if (cmd == "--stop-test" && Paths.Test) { await Send(new{status="ok"}); form.OnUI(form.Close); return; }
                if (cmd == "--toggle-language-test" && Paths.Test)
                {
                    await form.InvokeAsync(form.ToggleLanguage, cancel.Token);
                    await Send(new{status="ok"});
                    return;
                }
                if (cmd == "--minimize-test" && Paths.Test)
                {
                    await form.InvokeAsync(() => {form.WindowState=FormWindowState.Minimized;},cancel.Token);
                    await Send(new{status="ok"});return;
                }
                if (cmd == "--snapshot" && Paths.Test)
                {
                    var snap = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    form.OnUI(() => {
                        try
                        {
                            using var view = new Bitmap(form.Width,form.Height);
                            form.DrawToBitmap(view,new Rectangle(Point.Empty,form.Size));
                            // Hidden QA forms do not paint their child controls in WM_PRINT.
                            if (!form.Visible)
                            {
                                var offset = form.PointToScreen(Point.Empty) - (Size)form.Location;
                                foreach (Control child in form.Controls)
                                {
                                    var rect = child.Bounds;
                                    rect.Offset(offset);
                                    child.DrawToBitmap(view, rect);
                                }
                            }
                            view.Save(Path.Combine(Paths.Root,"window.png"),System.Drawing.Imaging.ImageFormat.Png);
                            snap.SetResult(true);
                        }
                        catch(Exception ex) { snap.SetException(ex); }
                    });
                    await snap.Task.WaitAsync(TimeSpan.FromSeconds(5));
                    var window = await form.InvokeAsync(()=>new{status="ok",state=form.WindowState.ToString(),visible=form.Visible,pinned=form.TopMost,everShown=form.EverShown,
                        title=form.Text,buttons=form.Controls.OfType<Button>().Select(b=>b.Text).ToArray()},cancel.Token);
                    await Send(window);return;
                }
                var rx = form.Current;
                if (rx == null) {await Send(new { status="offline",message="请在电脑接收窗口检查 Wi-Fi 和端口。"});return;}
                if (cmd == "--status")
                {
                    await Send(new {status=rx.Waiting?"waiting":rx.Manual?"ready":"paused",count=rx.Count,folder=Paths.Folder,fixedAvailable=form.FixedAvailable,editing=rx.Editing});
                    return;
                }
                if (cmd == null || !cmd.StartsWith("--wait ") || !int.TryParse(cmd[7..],out int seconds) || seconds is < 1 or > 600)
                {
                    await Send(new {status="invalid"});return;
                }
                try
                {
                    var result = rx.WaitAsync(TimeSpan.FromSeconds(seconds),cancel.Token);
                    form.OnUI(form.QueueNetworkCheck);
                    await Send(new { status="waiting", seconds });
                    // A terminated Codex turn must not leave a pending photo request.
                    var disconnected = reader.ReadLineAsync(cancel.Token).AsTask();
                    if (await Task.WhenAny(result,disconnected) == disconnected) {cancel.Cancel();return;}
                    string? path = await result;
                    if (path == null) await Send(new {status="no_photo"});
                    else await Send(Inbox.ForWait(path));
                }
                catch (InvalidOperationException) { await Send(new {status="busy",message="有其他对话正在等图，请稍后重试。"}); }
            }
            catch (Exception) { /* A client can close its stream at any time. */ }
            finally { cancel.Cancel(); }
        }
    }
    public static async Task<int> Client(string[] args)
    {
        var command = args[0];
        bool wait = command == "--wait";
        int timeout = 180;
        if (wait && args.Length > 1 && (!int.TryParse(args[1],out timeout) || timeout is < 1 or > 600))
        {
            Console.WriteLine("{\"status\":\"invalid\"}"); return 2;
        }
        using var client = new NamedPipeClientStream(".",Paths.Id,PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try {await client.ConnectAsync(command is "--show" or "--resident" ? 5000 : 500);}
        catch (TimeoutException)
        {
            if (!wait) {if (command!="--show") Console.WriteLine("{\"status\":\"offline\"}");return 3;}
            var psi = new ProcessStartInfo(Environment.ProcessPath!,"--background") {
                UseShellExecute=true,WorkingDirectory=AppContext.BaseDirectory
            };
            Process.Start(psi)?.Dispose();
            await client.ConnectAsync(14000);
        }
        using var output = new StreamWriter(client,Program.Utf8,1024,true){AutoFlush=true};
        using var input = new StreamReader(client,Program.Utf8,false,1024,true);
        await output.WriteLineAsync(wait ? command+" "+timeout : command);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(timeout+15+(wait ? 480 : 0)));
        while (await input.ReadLineAsync(limit.Token) is string line)
        {
            if (command is "--show" or "--resident") return 0;
            using var doc = JsonDocument.Parse(line);
            var status = doc.RootElement.GetProperty("status").GetString();
            if (status=="received")
            {
                var p = Path.GetFullPath(doc.RootElement.GetProperty("path").GetString()!);
                if (!string.Equals(Path.GetDirectoryName(p),Paths.Folder,StringComparison.OrdinalIgnoreCase)
                    || !p.EndsWith(".jpg",StringComparison.OrdinalIgnoreCase) || !File.Exists(p)
                    || (File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0) throw new IOException("照片路径无效。");
            }
            Console.WriteLine(line);
            Console.Out.Flush();
            if (wait && status=="waiting") continue;
            return status is "busy" or "invalid" or "offline" ? 3 : 0;
        }
        Console.WriteLine("{\"status\":\"disconnected\"}");
        return 4;
    }
}
