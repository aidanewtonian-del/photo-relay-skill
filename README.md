# 拍给电脑 · Photo Relay

用手机浏览器把照片发给同一局域网内的 Windows 电脑。用户可以直接发图，也可以圈出重点、加上箭头和文字。电脑分别保存未标注的 JPEG 和人工标注，随附的 Skill 让支持本机工具和读图的 AI 按需获取它们。

| 我现在想做什么 | 怎么操作 | 谁会读取 |
| --- | --- | --- |
| 先发照片，稍后提问 | 电脑手动启动「拍给电脑（后台接收）」，手机拍照或选图 | 先存本机。到目标聊天说 **读取刚发的照片** |
| 回应 Codex 的补拍请求 | 等手机显示「Codex 正在等图」，拍照并确认 | 正在等图的对话直接收到这一张 |
| 给多个位置各写一段文字 | 打开 **标注和提问**，在照片上画框，点编号逐个填写 | 图上只显示标记和数字，AI 按编号匹配文字和位置 |

![手机标注界面，示例图为模拟设备接口](docs/editor.png)

## 安装或升级

需要 Windows x64 和 .NET 9 桌面运行时。手机使用支持拍照或文件选择的现代浏览器。已有设备升级前先退出接收程序。不会改动配对、照片、系统网络或开机启动项。

1. 从 [Releases](https://github.com/aidanewtonian-del/photo-relay-skill/releases) 下载 Windows 套件并解压。若从源码安装，先按下方说明编译。
2. 在解压目录打开 PowerShell 7，运行 `.\Install.ps1 -Codex -Shortcut`。脚本安装到 `%LOCALAPPDATA%\PhotoRelay`。`-Codex` 安装 Skill 并更新用户 `AGENTS.md` 中 photo-relay 标记块。`-Shortcut` 在开始菜单添加手动后台入口。两个开关均可省略。升级前被替换的文件会备份至程序目录的 `backups` 内。
3. **初次配对**时双击套件内 `app\PhotoRelay.exe`，或运行 `& "$env:LOCALAPPDATA\PhotoRelay\PhotoRelay.exe"`。手机和电脑连接同一个可信 Wi-Fi。手机扫描窗口的固定入口，用浏览器打开并选择「添加到主屏幕」。已配对且保留原安装目录的用户只需重新打开或刷新原来的固定入口。
4. 开始菜单中的「拍给电脑（后台接收）」只在你点开后常驻。双击系统托盘图标打开接收窗口，右键可退出。窗口最小化后仍可用，关闭窗口则停止。若此前暂停过主动接收，先在窗口中点「开启主动接收」。单次等图可由 Codex 自行静默启动，超时或收到照片后自动退出临时进程。

## 手机操作

- **快速发送**。默认关闭标注。点「拍照发送」或「从相册选一张」，确认后自动发送。仅手机页面显示「Codex 正在等图」时才交给那次对话，否则进入本机收件箱。选择照片期间接收目标改变会拒绝旧请求，避免发错对话。
- **标注和提问**。打开开关后选图，干净照片会先传到电脑内存。可以只写文字、只画图，也可两者都用。支持圈选、箭头、方框、画笔、五种颜色、撤销和清空。点「发送标注和说明」才完成提交。「仅发原图」会丢弃编辑，「取消」会放弃本次发送。草稿最多保留 8 分钟，编辑过程中请不要刷新页面。
- **给每处标注单独写文字**。连续画几个方框，画完一个就会自动选中这个新编号。点图片上的数字或下方列表，给当前编号填写名称或说明，每处最多 80 个 UTF-16 单元。可以改名、清空该项文字或删除其中一个标注。删除后其余项依次重新编号，文字跟随对应的图形。整图说明或提问可以留空。
- **在后续任务中使用**。例如你给 1 号写“数据口”、2 号写“供电口”、3 号写“音频口”，之后可以说“读取我刚发的照片，比较 1 号和 2 号”。照片上的标记和数字对应独立的文字。AI 同时获得干净原图、编号图、各区域的位置及各自的说明。
- **指定照片**。主动发送的回执显示 8 位照片编号。多张未读时可以说“读取照片 a1b2c3d4，分析 2 号标注”，换成自己的编号。成功看图后会标记已读，原文件仍在，明确指定照片编号可以重读。未读列表不包含被动等图、草稿或 1.x 照片。Codex 没有自动加载新规则时可新开聊天，或显式使用 `$photo-relay`。

## 保存位置与隐私

Windows 的「图片」下有「拍给电脑」文件夹。手机网页会校正方向、缩放并重新编码为 JPEG，最长边不超过 3200 像素，每张最多 12 MiB。电脑保存该 JPEG 的原始字节。手机上的相机文件不变。

- 根目录放干净的 `照片_…_<id>.jpg`。标注不会改变干净图片，**不可用圈画遮盖敏感信息**。
- `标注` 存放笔画与文字 JSON，有笔画时附带编号图 JPG，有文字时另存一份同名 TXT 对照表。电脑接收窗口可以直接打开标注文件夹。
- `收件箱` 存完成记录和已读标记，`收件箱\对话` 用于单次等图。提交成功后才发布完成记录。删除某张照片时，按同一完整编号一并清理其标注、记录和已读标记。
- 接收程序不调用模型，不提供远程浏览或下载照片的功能。让 AI 读图时，模型服务会按该 AI 的设置处理图片和文字。若系统把「图片」目录同步到其他服务，文件可能随之同步。
- 传输使用 HTTP 明文，仅限可信、可互访的局域网。保管好手机快捷方式和配对信息，切勿公开二维码、完整链接或 `pairing.json`。泄露后可在接收窗口重置配对再保存新入口。

## 迁移到其他 AI

复制整个 [skills/photo-relay](skills/photo-relay) 文件夹。支持 Skill 的工具可直接使用 `SKILL.md`。不支持的工具可参考 [Codex-photo.md](Codex-photo.md) 配置相同流程。需要命令执行、本机文件访问和读图能力。仅有网页聊天框的 AI 无法自行读取电脑目录。

在 Windows 上，可通过接收程序读取本机数据。以下均为 PowerShell 命令，每行可单独使用，编号请替换为真实回执编号。

```powershell
$relay = "$env:LOCALAPPDATA\PhotoRelay\PhotoRelay.exe"
& $relay --status | ForEach-Object { $_ }
& $relay --inbox | ForEach-Object { $_ }
& $relay --read | ForEach-Object { $_ }
& $relay --read a1b2c3d4 | ForEach-Object { $_ }
& $relay --ack a1b2c3d4 | ForEach-Object { $_ }
& $relay --wait 180 | ForEach-Object { $_ }
```

没有 Windows 接收程序时，可用 Python 3.10+ 标准库脚本指向明确授权的照片根目录，保留其下原图、标注和收件箱的相对结构。脚本仅读取已完成的主动发送记录。脚本不负责跨设备同步，复制件的已读状态不会自动回写。

```sh
python skills/photo-relay/scripts/inbox.py --root "<照片根目录>" --read
```

输出 `received` 后，先看 `path`，再看可选的 `markedPath`。按 `number` 匹配 `regions` 和 `labels`，结合整图 `note` 回答。多张时先选照片编号。成功看图后对主动照片执行 `--ack <完整编号>`。详细字段见 [协议说明](skills/photo-relay/references/protocol.md)。

## 连接排查

手机页面打不开时先确认接收端正在运行。换网时，固定入口需要设备可以直连且 Wi-Fi 支持 `.local` 名称解析。VPN、访客网络、设备隔离或防火墙可能阻止直连。接收窗口可选择网卡、刷新网络或用临时 IP 入口扫码，不必重置固定入口。默认端口为 TCP 41783，固定地址使用 UDP 5353。不要将端口转发到公网。

## 编译和测试

使用 .NET 9 SDK 和 PowerShell 7，运行 `.\PhotoRelay\build.ps1`。脚本从 NuGet 获取固定版本的 QRCoder 与 ASP.NET Core 程序集，校验包哈希。输出为 `PhotoRelay\bin\release-app\PhotoRelay.exe`。第三方许可和声明位于 PhotoRelay 目录。

以下命令在 Windows 上依次运行。测试使用合成图片、临时配置和回环端口 41784。便携套件直接测试时，给最后三条命令追加 `--exe app/PhotoRelay.exe`。浏览器测试可使用已安装的 Chrome 或 Edge。

```powershell
python -m pip install pillow playwright
python -B qa/portable_test.py
python -B qa/resident_test.py
python -B qa/v2_test.py --browser
python -B qa/labels_test.py --browser
```

## 停用

退出托盘程序。移除开始菜单中的后台接收快捷方式、Codex 的 `skills/photo-relay` 文件夹和 `AGENTS.md` 中 photo-relay 起止标记之间的整块内容即可解除集成。其他规则应原样保留。保留配对配置可方便重装，移除接收程序不会自动删除照片。
