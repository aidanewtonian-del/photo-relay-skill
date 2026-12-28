using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Net.NetworkInformation;
using QRCoder;

namespace PhotoRelay;

internal sealed class MainForm : Form
{
    static Color Hex(string s) => ColorTranslator.FromHtml("#"+s);
    static readonly Color Navy=Hex("142744"), Muted=Hex("526580"), Blue=Hex("204ED4"), Teal=Hex("087864"), Edge=Hex("DAE4F1");
    readonly Settings cfg;
    readonly Bridge bridge;
    readonly ComboBox nets = new(){DropDownStyle=ComboBoxStyle.DropDownList,FlatStyle=FlatStyle.Flat};
    readonly Button copy,reset,open,annotations,toggle,refresh,alternate,language;
    readonly ToolTip tip = new(){AutoPopDelay=12000};
    readonly System.Windows.Forms.Timer toast = new(){Interval=2500};
    readonly System.Windows.Forms.Timer idle = new(){Interval=Paths.Test?3200:12000};
    readonly System.Windows.Forms.Timer networkCheck = new(){Interval=Paths.Test?450:1200};
    readonly Image logo;
    Bitmap? qr;
    LocalName? publisher;
    volatile Link? active;
    bool temporary;
    bool CanPublish => Paths.Test || publisher!=null;
    string url="";
    bool english=DesktopLanguage.English();
    readonly record struct Message(string Zh, string En);
    Message? error,feedback;
    string T(string zh, string en) => english ? en : zh;
    string T(Message? message) => message is { } m ? T(m.Zh, m.En) : "";
    bool starting, shutting, listening, background, resident;
    NotifyIcon? tray;
    internal bool EverShown;
    volatile Receiver? receiver;
    public Receiver? Current => active!=null ? receiver : null;
    public bool FixedAvailable => active!=null && CanPublish;
    float Zoom => DeviceDpi/96f;
    int S(float v) => (int)Math.Round(v*Zoom);
    Rectangle R(float x,float y,float w,float h)=>new(S(x),S(y),S(w),S(h));
    public MainForm(Settings settings)
    {
        cfg=settings;
        bridge=new(this);
        Icon=Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        using(var m=new MemoryStream(Assets.IconPng)) using(var b=Image.FromStream(m)) logo=new Bitmap(b);
        AutoScaleMode=AutoScaleMode.None;
        DoubleBuffered=true;
        FormBorderStyle=FormBorderStyle.FixedSingle;
        StartPosition=FormStartPosition.CenterScreen;
        MaximizeBox=false;
        BackColor=Hex("F4F7FB");
        ClientSize=new Size(S(700),S(574));
        if(Paths.Test) { ShowInTaskbar=false; Opacity=0; }
        language=Btn("",397,23,92,34,ToggleLanguage);
        language.BackColor=Color.White;
        language.FlatAppearance.BorderSize=1;
        language.FlatAppearance.BorderColor=Edge;
        copy=Btn("",35,397,104,37,()=>{
            try { Clipboard.SetText(url); Note("配对链接已复制，请勿分享给他人。","Link copied. Keep your pairing link private."); }
            catch { Note("复制失败，请用手机扫描二维码。","Could not copy the link. Scan the QR code with your phone."); }
        });
        alternate=Btn("",148,397,139,37,()=>{
            temporary=!temporary;
            SetLink();
            Sync();
        });
        reset=Btn("",515,405,141,32,async ()=>{
            if (!ConfirmReset()) return;
            cfg.Token=Settings.NewSecret();
            await Start(false,true);
        });
        open=Btn("",340,356,165,37,()=>{
            try { Directory.CreateDirectory(Paths.Folder); Process.Start(new ProcessStartInfo(Paths.Folder){UseShellExecute=true}); }
            catch {Note("无法打开照片文件夹，请检查访问权限。","Could not open the photos folder. Check folder permissions.");}
        },true);
        annotations=Btn("",340,405,165,32,()=>{
            try
            {
                var dir=Directory.CreateDirectory(Path.Combine(Paths.Folder,"标注"));
                if ((dir.Attributes & FileAttributes.ReparsePoint)!=0)
                {
                    Note("标注文件夹不能是链接。","The annotations folder cannot be a link.");
                    return;
                }
                Process.Start(new ProcessStartInfo(dir.FullName){UseShellExecute=true});
            }
            catch {Note("无法打开标注文件夹，请检查访问权限。","Could not open the annotations folder. Check folder permissions.");}
        });
        toggle=Btn("",515,356,141,37,()=>{
            var rx=receiver;
            if (rx == null) return;
            if (rx.Waiting) {rx.CancelWait(); Note("已取消本次等图。","Photo request canceled.");}
            else
            {
                cfg.Manual=!rx.Manual;
                rx.Manual=cfg.Manual;
                try {cfg.Save();} catch{Note("无法保存接收偏好。","Could not save the inbox preference.");}
            }
            Sync();
        });
        refresh=Btn("",540,135,116,34,async ()=>await Start(true));
        nets.Bounds=R(340,137,188,32);
        nets.Font=new Font("Microsoft YaHei UI",S(14),GraphicsUnit.Pixel);
        nets.DropDownWidth=S(315);
        nets.ForeColor=Navy;
        nets.FormattingEnabled=true;
        nets.Format+=(_,e)=>{
            if(Paths.Test && e.ListItem is Link link) e.Value=T("本机测试","Loopback")+"   "+link.IP;
        };
        nets.SelectionChangeCommitted+=async (_,_)=>await Start(false);
        Controls.Add(nets);
        tip.SetToolTip(open,Paths.Folder);
        ApplyLanguage();
        networkCheck.Tick+=async (_,_)=>{
            if(starting||shutting)return;
            try
            {
                var available=Link.All();
                var choice=Best(available);
                if(choice!=active || (active!=null && !CanPublish && !Paths.Test))
                {
                    if(!Paths.Test)networkCheck.Stop();
                    await Start(true);
                }
                else if(!Paths.Test && active!=null)networkCheck.Stop();
            }
            catch(NetworkInformationException){ }
            catch(IOException){ }
        };
        toast.Tick+=(_,_)=>{feedback=null;toast.Stop();Invalidate();};
        VisibleChanged+=(_,_)=>{ if(Visible) EverShown=true; };
        idle.Tick+=(_,_)=>{
            idle.Stop();
            if(background&&!resident&&!starting&&!shutting&&receiver?.Waiting!=true) Close();
        };
        FormClosing+=(_,_)=>{
            shutting=true;
            tray?.ContextMenuStrip?.Dispose();
            tray?.Dispose();
            if(!Paths.Test) NetworkChange.NetworkAddressChanged-=AddressChanged;
            networkCheck.Stop();
            publisher?.Dispose();publisher=null;
            if(listening) bridge.Dispose();
            receiver?.Dispose();
            receiver=null;
        };
        FormClosed+=(_,_)=>{qr?.Dispose();logo.Dispose();tip.Dispose();toast.Dispose();idle.Dispose();networkCheck.Dispose();};
    }
    public void Reside()
    {
        if(!background || resident) return;
        resident=true;
        idle.Stop();
        if(receiver!=null) receiver.Manual=cfg.Manual;
        if(!Paths.Test)
        {
            var menu=new ContextMenuStrip();
            menu.Items.Add("",null,(_,_)=>BringUp());
            menu.Items.Add("",null,(_,_)=>Close());
            tray=new NotifyIcon{Icon=Icon,Text=Text,ContextMenuStrip=menu,Visible=true};
            ApplyLanguage();
            tray.DoubleClick+=(_,_)=>BringUp();
        }
        Sync();
    }
    public void Run(bool silent, bool stay)
    {
        background=silent;
        async void Initialize()
        {
            if(stay) Reside();
            if(!Paths.Test) NetworkChange.NetworkAddressChanged+=AddressChanged;
            await Start(true);
            if(!shutting){bridge.Run();listening=true;}
        }
        if(!silent)
        {
            Shown+=(_,_)=>Initialize();
            Application.Run(this);
            return;
        }
        // Create just a message loop and handle. Application.Run(this) would show the QR.
        ShowInTaskbar=false;
        FormClosed+=(_,_)=>Application.ExitThread();
        _=Handle;
        BeginInvoke((Action)Initialize);
        Application.Run();
    }
    void AddressChanged(object? sender,EventArgs args)
    {
        try { OnUI(QueueNetworkCheck); }
        catch (InvalidOperationException) { }
    }
    public void QueueNetworkCheck()
    {
        if(shutting)return;
        networkCheck.Stop();
        networkCheck.Start();
    }
    Link? Best(List<Link> links)
    {
        var first=links.FirstOrDefault();
        return links.FirstOrDefault(n=>n.Name==cfg.Interface && (n.Rank<4 || first?.Rank>=4))??first;
    }
    public void OnUI(Action action)
    {
        if (IsHandleCreated&&!shutting&&!IsDisposed) BeginInvoke(action);
    }
    public void BringUp()
    {
        // Only explicit manual launches ask a running instance to reveal its window.
        if(background)
        {
            background=false;
            idle.Stop();
            if(receiver!=null) receiver.Manual=cfg.Manual;
            if(!Paths.Test) ShowInTaskbar=true;
            Sync();
        }
        if (WindowState==FormWindowState.Minimized) WindowState=FormWindowState.Normal;
        if(!Screen.AllScreens.Any(s=>s.WorkingArea.Contains(Bounds))) CenterToScreen();
        Show();
        // Windows may decline a foreground activation from a background process.
        // Raise the QR once, without leaving the window pinned above the user's work.
        bool wasTopMost=TopMost;
        try
        {
            TopMost=true;
            BringToFront();
            if(!Paths.Test) Activate();
        }
        finally { TopMost=wasTopMost; }
    }
    void Note(string zh,string en){feedback=new(zh,en);toast.Stop();toast.Start();Invalidate();}

    internal void ToggleLanguage()
    {
        english=!english;
        ApplyLanguage();
        // Leave the listener, pending uploads, pairing URL and current wait untouched.
        Sync();
        if (!DesktopLanguage.Save(english))
            Note("无法保存语言偏好，本次切换仍有效。","Language changed for this session only. Could not save your preference.");
    }

    void ApplyLanguage()
    {
        Text=T("拍给电脑","Photo Relay");
        language.Text=T("English","中文");
        language.AccessibleName=T("切换到英语 / Switch to English","Switch to Chinese / 切换到中文");
        tip.SetToolTip(language,language.AccessibleName);
        copy.Text=T("复制链接","Copy link");
        reset.Text=T("重置配对","Reset pairing");
        open.Text=T("打开照片文件夹","Open photos");
        annotations.Text=T("打开标注文件夹","Open annotations");
        refresh.Text=T("刷新网络","Refresh");
        nets.AccessibleName=T("接收照片使用的本机网络","PC network for receiving photos");
        tip.SetToolTip(annotations,T("查看带编号的照片、标注文字和整图备注","View numbered photos, labels and notes"));
        tip.SetToolTip(reset,T("使旧链接失效并生成全新的二维码","Invalidate the old link and create a new QR code"));
        tip.SetToolTip(refresh,T("换网后会自动更新，也可以点击立即刷新","Network changes are detected automatically. Click to refresh now."));
        if(tray?.ContextMenuStrip is { } menu)
        {
            menu.Items[0].Text=T("打开接收窗口","Open receiver");
            menu.Items[1].Text=T("退出接收","Exit");
        }
    }

    bool ConfirmReset()
    {
        using var font=new Font("Microsoft YaHei UI",S(14),GraphicsUnit.Pixel);
        using var dialog=new Form {
            Text=T("重新配对？","Reset pairing?"), ClientSize=new Size(S(422),S(153)),
            FormBorderStyle=FormBorderStyle.FixedDialog, AutoScaleMode=AutoScaleMode.None,
            MaximizeBox=false,MinimizeBox=false,ShowInTaskbar=false,ShowIcon=false,
            StartPosition=FormStartPosition.CenterParent,BackColor=Color.White,
            Font=font
        };
        dialog.Controls.Add(new Label {
            Bounds=R(22,18,378,71),ForeColor=Navy,
            Text=T("原有手机快捷方式将失效，需要重新扫码。已保存的照片会保留。",
                   "Your current phone shortcut will stop working. Scan the new QR code to pair again. Your saved photos will stay on this PC.")
        });
        var cancel=new Button {Text=T("取消","Cancel"),Bounds=R(165,100,92,34),DialogResult=DialogResult.Cancel};
        var confirm=new Button {Text=reset.Text,Bounds=R(267,100,134,34),DialogResult=DialogResult.OK};
        dialog.Controls.AddRange([cancel,confirm]);
        dialog.CancelButton=cancel;
        dialog.ActiveControl=cancel;
        return dialog.ShowDialog(this)==DialogResult.OK;
    }
    Button Btn(string title,int x,int y,int w,int h,Action pressed,bool primary=false)
    {
        var b=new Button{ Text=title, Bounds=R(x,y,w,h), FlatStyle=FlatStyle.Flat, Cursor=Cursors.Hand,
            UseVisualStyleBackColor=false, Font=new("Microsoft YaHei UI",S(14),FontStyle.Regular,GraphicsUnit.Pixel),
            BackColor=primary ? Blue : Hex("EDF3FF"),ForeColor=primary ? Color.White : Blue, TabStop=true};
        b.FlatAppearance.BorderSize=0;
        b.FlatAppearance.MouseOverBackColor=primary?Hex("163CB2"):Hex("DDE9FF");
        b.Click+=(_,_)=>pressed();
        Controls.Add(b);
        return b;
    }
    void SetLink()
    {
        qr?.Dispose();qr=null;url="";
        if(active==null)return;
        if(!CanPublish)temporary=true;
        string host=temporary ? active.IP.ToString() : cfg.HostName;
        url=$"http://{host}:{Paths.Port}/?k={cfg.Token}";
        qr=BuildQR(url);
    }
    async Task Start(bool scan,bool resetPair=false)
    {
        if(starting||shutting)return;
        starting=true;
        publisher?.Dispose();publisher=null;
        active=null;
        error=null;url="";feedback=null;
        qr?.Dispose();qr=null;
        Sync();
        try
        {
            if(resetPair && receiver!=null)
            {
                var old=receiver;
                receiver=null;
                await Task.Run(old.Dispose);
            }
            if (shutting) return;
            if(scan)
            {
                var links=Link.All();
                nets.Items.Clear();
                foreach(var n in links) nets.Items.Add(n);
                if(links.Count>0) nets.SelectedItem=Best(links);
            }
            if(nets.SelectedItem is not Link link)
            {
                if(receiver!=null)await receiver.RebindAsync(null,Paths.Port);
                error=new("请连接 Wi-Fi 后点「刷新网络」。","Connect to Wi-Fi, then click Refresh.");
                return;
            }
            if(!scan||string.IsNullOrEmpty(cfg.Interface)) cfg.Interface=link.Name;
            cfg.Save();
            if(receiver==null)
            {
                receiver=new Receiver(Paths.Folder,cfg.Token,Assets.Html,(!background||resident)&&cfg.Manual,cfg.HostName);
                receiver.Changed+=()=>OnUI(Sync);
            }
            await receiver.RebindAsync(link.IP,Paths.Port);
            if(shutting)return;
            active=link;
            if(!Paths.Test)
            {
                try {publisher=new LocalName(link.IP,cfg.HostName);}
                catch(Exception ex) when(ex is System.Net.Sockets.SocketException or NetworkInformationException or InvalidOperationException or NotSupportedException)
                { error=new("固定地址暂不可用，请使用临时 IP 入口。","Permanent link unavailable. Use the temporary IP link."); }
            }
            temporary=!CanPublish;
            SetLink();
        }
        catch (Exception ex)
        {
            if(shutting)return;
            active=null;
            publisher?.Dispose();publisher=null;
            error=ex is IOException
                ? new($"请检查接收端口 {Paths.Port} 和存储权限。",$"Check port {Paths.Port} and folder permissions.")
                : new("请重新选择网络或刷新。","Select another network or click Refresh.");
            if(Paths.Test)File.WriteAllText(Path.Combine(Paths.Root,"gui-error.log"),ex.ToString());
        }
        finally
        {
            starting=false;
            if(!shutting)
            {
                if(Paths.Test||active==null&&receiver?.Waiting==true)networkCheck.Start();
                Sync();
            }
        }
    }
    Bitmap BuildQR(string data)
    {
        using var gen=new QRCodeGenerator();
        using var matrix=gen.CreateQrCode(data,QRCodeGenerator.ECCLevel.M);
        int modules=matrix.ModuleMatrix.Count;
        int cell=Math.Max(1,S(239)/modules);
        int size=cell*modules;
        var img=new Bitmap(size,size);
        using var g=Graphics.FromImage(img);
        g.Clear(Color.White);
        using var ink=new SolidBrush(Hex("081A35"));
        for(int y=0;y<modules;y++)
            for(int x=0;x<modules;x++)
                if(matrix.ModuleMatrix[y][x])g.FillRectangle(ink,x*cell,y*cell,cell,cell);
        return img;
    }
    string StatusText(bool online,bool waiting) =>
        starting ? T("正在启动","Starting") :
        !online ? T("未连接","Offline") :
        waiting ? T("Codex 正在等图","Waiting for photo") :
        cfg.Manual ? T("主动接收已开启","Inbox ready") : T("主动接收已暂停","Inbox paused");

    void Sync()
    {
        bool online=active!=null, waiting=receiver?.Waiting==true;
        // The last page poll can still get its delivery acknowledgement, but no second
        // photo is accepted. A new request reuses the process and stops this timer.
        idle.Stop();
        if(background&&!resident&&!starting&&!shutting&&!waiting) idle.Start();
        if(tray!=null) tray.Text=Text+" · "+StatusText(online,waiting);
        copy.Enabled=online;
        alternate.Enabled=online&&CanPublish;
        alternate.Text=temporary?T("切回固定入口","Permanent link"):T("临时 IP 入口","Temporary IP");
        reset.Enabled=online&&!waiting;
        toggle.Enabled=online||waiting;
        toggle.Text=waiting?T("取消本次等待","Cancel request"):cfg.Manual?T("暂停主动接收","Pause inbox"):T("开启主动接收","Enable inbox");
        tip.SetToolTip(toggle,waiting ? T("结束本次对话的等图请求","Cancel the current chat’s photo request") :
            T("暂停主动接收后，仅在 Codex 发起等图时接收一张。","When paused, photos are accepted only while a chat is waiting."));
        refresh.Enabled=nets.Enabled=!starting&&!waiting;
        Invalidate();
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g=e.Graphics;
        g.SmoothingMode=SmoothingMode.AntiAlias;
        g.TextRenderingHint=TextRenderingHint.ClearTypeGridFit;
        void Box(int x,int y,int w,int h,int r,Color color,bool outline=false)
        {
            var rect=R(x,y,w,h);int d=S(r*2);
            using var p=new GraphicsPath();
            p.AddArc(rect.X,rect.Y,d,d,180,90);
            p.AddArc(rect.Right-d,rect.Y,d,d,270,90);
            p.AddArc(rect.Right-d,rect.Bottom-d,d,d,0,90);
            p.AddArc(rect.X,rect.Bottom-d,d,d,90,90);
            p.CloseFigure();
            using var brush=new SolidBrush(color);g.FillPath(brush,p);
            if(outline){using var pen=new Pen(Edge,1);g.DrawPath(pen,p);}
        }
        void Txt(string str,int x,int y,int w,int h,int font,Color color,bool bold=false,bool center=false)
        {
            using var f=new Font("Microsoft YaHei UI", S(font),bold ? FontStyle.Bold:FontStyle.Regular, GraphicsUnit.Pixel);
            var flags=TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.EndEllipsis|TextFormatFlags.NoPrefix|TextFormatFlags.NoPadding;
            TextRenderer.DrawText(g,str,f,R(x,y,w,h),color,flags|(center?TextFormatFlags.HorizontalCenter:TextFormatFlags.Left));
        }
        bool online=active!=null,waiting=receiver?.Waiting==true;
        g.DrawImage(logo,R(24,19,42,42));
        Txt(Text,80,16,292,46,24,Navy,true);
        var good=online&&(waiting||cfg.Manual);
        Box(502,24,174,32,16,good ? Hex("DEF5EE"):Hex("E4EAF3"));
        Txt(StatusText(online,waiting),502,24,174,32,14,good?Teal:Muted,true,true);
        Box(22,82,278,379,18,Color.White,true);
        Box(316,82,362,379,18,Color.White,true);
        Txt(temporary?T("临时 IP 入口","Temporary IP link"):T("固定入口 · 扫码保存一次","Permanent link · Scan once"),35,98,252,30,english?16:17,temporary?Hex("A45910"):Navy,true,true);
        if(qr!=null)
            g.DrawImageUnscaled(qr,S(161)-qr.Width/2,S(240)-qr.Height/2);
        else Txt(starting?T("正在生成二维码…","Creating QR code…"):T("等待网络连接","Waiting for a network"),35,210,252,42,16,Muted,false,true);
        if(active!=null) Txt(temporary?active.IP.ToString():cfg.HostName,29,354,264,29,14,temporary?Hex("A45910"):Blue,true,true);
        Txt(T("电脑网络","PC network"),340,99,250,27,16,Navy,true);
        using var line=new Pen(Edge);
        g.DrawLine(line,S(340),S(189),S(656),S(189));
        string title=starting ? T("正在连接…","Connecting…") :
            !online ? T("接收端未启动","Receiver offline") :
            waiting ? T("请在手机上点「拍照发送」","Take a photo on your phone") :
            cfg.Manual ? T("可以接收照片和标注了","Ready for photos") :
            T("仅在 Codex 等图时接收","Chat requests only");
        Txt(title,340,202,317,37,21,waiting?Teal:Navy,true);
        string explanation=starting ? T("正在准备手机拍照页。","Preparing the phone page.") :
            !online ? T(error) :
            waiting ? T("发送完成后，当前对话会读取原图和标注。","The waiting chat will read your photo.") :
            cfg.Manual ? T("发完后，在聊天里说「读取刚发的照片」。","After sending, ask “Read my phone photo.”") :
            T("对话开始等图后，手机页面将自动更新。","Your phone updates when a chat is ready.");
        Txt(explanation,340,240,319,27,english?13:14,Muted);
        Box(340,275,316,62,10,Hex("F4F7FB"));
        var last=receiver?.LastPath;
        int count=receiver?.Count??0;
        Txt(T($"本次已接收  {count}  张",$"Received this session  ·  {count}"),352,281,295,22,14,Navy,true);
        Txt(last==null ? T("保存位置  ·  图片 / 拍给电脑","Saved in  ·  Pictures / 拍给电脑") :
            T("最近接收  ·  ","Latest ID  ·  ")+Path.GetFileNameWithoutExtension(last).Split('_')[^1][..8],352,305,295,24,13,Muted);
        Txt(T("固定入口","Pair once"),25,475,84,26,14,Blue,true);
        Txt(T("手机与电脑连同一 Wi-Fi。扫固定码，打开后在浏览器菜单中选「添加到主屏幕」。",
            "Use the same Wi-Fi. Scan the code and choose Add to Home Screen."),105,475,571,26,14,Navy);
        Txt(T("临时入口","Fallback"),25,503,84,26,14,Blue,true);
        Txt(T("如果网络不支持 .local，可切换「临时 IP 入口」扫码。保留原来的固定快捷方式。",
            "If .local fails, scan the temporary IP code. Keep your permanent shortcut."),105,503,571,26,14,Navy);
        Txt(feedback!=null?T(feedback):online&&!CanPublish?T(error):T(
            "仅在可信 Wi-Fi 使用。HTTP 传输未加密，请勿分享二维码或链接。关闭窗口即停止接收。",
            "Trusted Wi-Fi only. HTTP is unencrypted. Keep links private. Closing this window stops reception."),
            25,536,650,23,13,feedback!=null?Teal:Muted);
    }
}
