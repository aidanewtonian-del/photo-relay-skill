using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;

namespace PhotoRelay;

internal static class Assets
{
    public static readonly byte[] IconPng = Resource("icon.png");
    public static readonly string Html = Encoding.UTF8.GetString(Resource("mobile.html"));
    public static byte[] Resource(string file)
    {
        using var stream = typeof(Assets).Assembly.GetManifestResourceStream("PhotoRelay." + file)!;
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }
}

internal record Link(string Name, IPAddress IP, int Rank)
{
    public override string ToString() => $"{Name}   {IP}";
    public static List<Link> All()
    {
        if (Paths.Test)
        {
            var testAddress=Path.Combine(Paths.Root,"address.txt");
            var ip = File.Exists(testAddress) && IPAddress.TryParse(File.ReadAllText(testAddress).Trim(),out var parsed)
                && parsed.AddressFamily==AddressFamily.InterNetwork && IPAddress.IsLoopback(parsed) ? parsed : IPAddress.Loopback;
            return [new("本机测试", ip, 0)];
        }
        var list = new List<Link>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType
                is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.GigabitEthernet)) continue;
            try
            {
                var info = nic.GetIPProperties();
                var gateway = info.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
                var wifi = nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211;
            var virtualNic = System.Text.RegularExpressions.Regex.IsMatch(nic.Description + " " + nic.Name, "VMware|Hyper-V|VirtualBox|TAP-Windows|VPN|Wintun|Mihomo|vEthernet", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            if (virtualNic) continue;
                foreach (var u in info.UnicastAddresses)
                {
                    var ip = u.Address;
                    var b = ip.GetAddressBytes();
                    if (b.Length != 4 || u.DuplicateAddressDetectionState != DuplicateAddressDetectionState.Preferred) continue;
                    if (!(b[0] == 10 || b[0] == 192 && b[1] == 168 || b[0] == 172 && b[1] is >= 16 and <= 31)) continue;
                    list.Add(new(nic.Name, ip, (gateway ? 0 : 4) + (wifi ? 0 : 1) + (virtualNic ? 10 : 0)));
                }
            }
            catch (NetworkInformationException) { }
        }
        return list.OrderBy(n => n.Rank).ToList();
    }
}
internal static class Paths
{
    static readonly string? TestRoot = Environment.GetEnvironmentVariable("PHOTO_RELAY_TEST_ROOT");
    internal static readonly bool Test = !string.IsNullOrWhiteSpace(TestRoot);
    internal static readonly int Port = Test ? 41784 : 41783;
    internal static readonly string Root = Test ? Path.GetFullPath(TestRoot!) : Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PhotoRelay");
    internal static readonly string Folder = Test ? Path.Combine(Root, "photos") : Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyPictures, Environment.SpecialFolderOption.DoNotVerify), "拍给电脑");
    internal static readonly string Config = Path.Combine(Root, "pairing.json");
    internal static readonly string Id = "PhotoRelay.1." + WindowsIdentity.GetCurrent().User!.Value +
        (Test ? ".QA." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Root)))[..12] : "");
}
internal sealed class Settings
{
    // The name is public and must be independent of the private upload credential.
    public string DeviceId { get; set; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(5)).ToLowerInvariant();
    [System.Text.Json.Serialization.JsonIgnore]
    public string HostName => $"paigei-{DeviceId}.local";
    public string Token { get; set; } = NewSecret();
    public string Interface { get; set; } = "";
    public bool Manual { get; set; } = true;
    public static string NewSecret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(20));
    public static Settings Load()
    {
        Directory.CreateDirectory(Paths.Root);
        Directory.CreateDirectory(Paths.Folder);
        if (File.Exists(Paths.Config))
        {
            try
            {
                var previous = JsonSerializer.Deserialize<Settings>(File.ReadAllText(Paths.Config));
                if (previous?.Token is { Length:40 } t && t.All(Uri.IsHexDigit))
                {
                    if(previous.DeviceId is not {Length:10} || !previous.DeviceId.All(Uri.IsHexDigit))
                        previous.DeviceId=Convert.ToHexString(RandomNumberGenerator.GetBytes(5));
                    previous.DeviceId=previous.DeviceId.ToLowerInvariant();
                    return previous;
                }
            }
            catch (JsonException) { }
            File.Copy(Paths.Config, Paths.Config + "." + Guid.NewGuid().ToString("N") + ".bak");
        }
        var s = new Settings();
        s.Save();
        return s;
    }
    public void Save()
    {
        var tmp = Paths.Config + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this));
        File.Move(tmp, Paths.Config, true);
    }
}

internal static class Program
{
    public static readonly UTF8Encoding Utf8 = new(false);
    public static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    [STAThread]
    static int Main(string[] args)
    {
        bool resident = args is ["--resident"];
        bool background = resident || args is ["--background"];
        bool cli = args.Length > 0 && !background;
        try
        {
            if (cli)
            {
                Console.OutputEncoding = Utf8;
                if (args[0] is "--inbox" or "--read" or "--ack") return Inbox.Run(args);
                if (args[0] is not ("--wait" or "--status" or "--stop-test" or "--snapshot" or "--minimize-test" or "--toggle-language-test"))
                { Console.WriteLine("{\"status\":\"invalid\"}"); return 2; }
                if (!Paths.Test && args[0] is not ("--wait" or "--status")) return 2;
                return Bridge.Client(args).GetAwaiter().GetResult();
            }
            // Both the shortcut and the downloadable file use the same installed copy and firewall rule.
            string installed = Path.Combine(Paths.Root, "PhotoRelay.exe");
            if (!Paths.Test && !string.Equals(Environment.ProcessPath,installed,StringComparison.OrdinalIgnoreCase)
                && File.Exists(installed) && SameProgram(installed))
            {
                Process.Start(new ProcessStartInfo(installed,background ? args[0] : ""){UseShellExecute=true,WorkingDirectory=Paths.Root})?.Dispose();
                return 0;
            }
            using var single = new Mutex(true, @"Local\" + Paths.Id, out var first);
            if (!first)
            {
                if(resident || !background) Bridge.Client([resident ? "--resident" : "--show"]).GetAwaiter().GetResult();
                return 0;
            }
            ApplicationConfiguration.Initialize();
            using var form = new MainForm(Settings.Load());
            form.Run(background, resident);
            return 0;
        }
        catch (Exception ex)
        {
            if (cli) Console.WriteLine(JsonSerializer.Serialize(new { status="error", message=ex.Message }, Json));
            else if (Paths.Test) File.WriteAllText(Path.Combine(Paths.Root,"startup-error.log"),ex.ToString());
            else if (!background)
            {
                bool en = DesktopLanguage.English();
                MessageBox.Show((en ? "Photo Relay could not start.\n" : "接收端无法启动。\n") + ex.Message,
                    en ? "Photo Relay" : "拍给电脑", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            return 1;
        }
    }
    static bool SameProgram(string path)
    {
        using var a = File.OpenRead(path);
        using var b = File.OpenRead(Environment.ProcessPath!);
        return a.Length == b.Length && SHA256.HashData(a).SequenceEqual(SHA256.HashData(b));
    }
}
