# Photo Relay v2

根目录为 Windows 已知文件夹「图片」下的「拍给电脑」，也可指定已获授权的副本。电脑接收端负责写入，AI 在用户要求后按回执读取。不要监听 JPEG 文件的创建事件。

| 文件 | 内容 |
| --- | --- |
| `照片_yyyyMMdd_HHmmss_fff_<id>.jpg` | 手机网页传来的未标注 JPEG，已经转正和缩放 |
| `标注/<同名>.json` | 可选，文字和归一化笔画 |
| `标注/<同名>.jpg` | 有笔画时附带。2.1 起仅叠加笔画和数字编号，不渲染标注文字 |
| `标注/<同名>.txt` | 有逐项文字或整图备注时，另存可直接阅读的 UTF-8 对照表 |
| `收件箱/<id>.json` | 主动发送的完成记录，最后一步原子发布 |
| `收件箱/<id>.read` | 成功读取后的空标记，不会删除照片 |
| `收件箱/对话/<id>.json` | 仅本次等图使用的完成记录，禁止从主动收件箱读取 |

`<同名>` 指去掉扩展名的文件名。`id` 是 32 位小写十六进制字符串，手机显示前 8 位。草稿仅保留在内存，最长 8 分钟。提交、取消、超时和接收目标变更会使相关旧凭据失效。文件缺失或不完整时请停止，勿寻找其他照片替代。

## 完成记录

UTF-8 JSON。`schema` 为 `photo-relay/2`，另含 `id`、`createdAt`（UTC ISO 8601）、`origin`（`push` 或 `wait`）、`original`、`marked`、`layer`、`note`。文件名均为根目录下的相对路径，以 `/` 分隔。无图层时 `marked` 和 `layer` 为 null，`note` 为空字符串。只有文字时 `marked` 为 null。应严格验证目录、同名关系及编号，不允许链接或路径跳转。

标注 JSON 为 `version=1`，包含 `id`、`original`、`width`、`height`、`note`、`marks`、`coordinates=normalized-top-left`、`strokeWidth=fraction-of-shorter-side`。每笔含 `kind`（`pen`、`ellipse`、`rect`、`arrow`）、`color`（#RRGGBB）、`width`（短边的比例）和 `points`（从左上角起的 [x,y]，每轴 0 至 1）。原图像素坐标为 `x × (width − 1)`、`y × (height − 1)`。矩形和椭圆由边框的两个对角点给出，箭头由尾指向头。每条记录最多 2000 个 UTF-16 文字单元、80 笔、8000 个点，每笔最多 1500 个点。

## 标注编号与逐项文字（2.1 起）

编号从 1 开始，等于 `marks` 中的位置加一，随最终提交固定。每个项目有可选的 `label` 单行文字，最多 80 个 UTF-16 单元。整图 `note` 仍是独立字段。空白标签省略，原有未写标签的数据仍可用。TXT 是阅读副本，AI 以 JSON 为准。

`received` 新增两个数组。`regions` 的每一项提供 `number`、`kind`、`color`、`bounds`（归一化的左、上、右、下）和 `tip`（箭头终点，其他为 null）。`labels` 只包含有文字的项，每项含 `number`、`kind`、`label`。两组数据用相同的 `number` 关联。没有标注时均为空数组。不要将图内编号用作 `--read` 的照片编号。

## 读取接口

- `--inbox` 给出 `status=inbox`、`count` 与至多 100 项 `items`（编号、短编号、文件时间）。不读取照片内容。
- `--read` 只在恰好一条未读时返回 `received`。`--read <id>` 可按唯一的 8 位前缀或完整编号重读。`empty` 表示没有匹配，`multiple` 表示需要选择，返回与未读列表一致的 count 及至多 100 个 items，超出时可指定编号。`invalid` 表示参数错误，`unavailable` 表示记录损坏或不可访问。
- `received` 包含 `origin`、`id`、`createdAt`、绝对路径 `path`、`markedPath`、`layerPath` 与 `note`。无论是否有图层，只有完成记录发布后才返回。`--ack <id>` 创建标记并返回 `acknowledged`。读取和标记是独立操作，多个 AI 同时读同一项时不会自动加锁。
- Windows 专用 `--wait 180` 独占下一次新提交，按行返回 `waiting` 和最终 `received` 或 `no_photo`。支持 1 至 600 秒的初始等待。开始编辑时允许继续等待首个草稿的编辑时间，客户端需保留进程。`busy`、`offline` 或 `disconnected` 不代表收到照片。不可把已提交的主动照片转到等待中的对话。
