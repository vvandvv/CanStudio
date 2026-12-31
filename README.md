# CanStudio · USB-CAN 调试台

基于 WPF（.NET 8 / x86）的 USBCAN-II 收发调试工具，用于 CAN 报文的手动发送、录制回放、预期回复检查与接收分析。

---

## 1. 环境要求

### 开发环境

| 项目 | 要求 |
|---|---|
| 操作系统 | Windows 10 / 11（x64 即可） |
| SDK | .NET 8 SDK（含 WPF 支持） |
| IDE | Visual Studio 2022（推荐，勾选“.NET 桌面开发”），或 VS Code + C# Dev Kit |
| 目标平台 | **x86（32 位）**，因为厂商库 `ControlCAN.dll` 只有 32 位版本 |

### 运行环境

| 项目 | 要求 |
|---|---|
| 操作系统 | Windows 10 / 11 |
| 运行时 | .NET 8 Desktop Runtime **x86**（框架依赖发布时需要；见第 3 节的自包含发布可免装） |
| 硬件 | USBCAN-II（或其他兼容 ControlCAN 的 USBCAN 设备），需要先装好厂商驱动 |
| VC 运行库 | **不需要**单独安装 VC++ 2008 运行库，仓库已内置 `Microsoft.VC90.CRT` / `Microsoft.VC90.MFC` 私有程序集 |

> 注意：程序必须保持 **x86**。改成 AnyCPU/x64 会因为 32 位 `ControlCAN.dll` 无法加载而连接设备失败。

---

## 2. 编译

### 命令行（推荐，脚本化）

源码与可执行程序是**分开**的：

| 用途 | 目录 |
| --- | --- |
| 源码（仓库） | `D:\MyApps\CanStudio` |
| 可运行程序（发布产物） | `C:\Toolx\CanStudioApp`（仓库外，不进 git） |

最省事的方式是用仓库根目录的 [publish.ps1](publish.ps1)（会先关掉正在运行的实例，再发布到 `C:\Toolx\CanStudioApp`）：

```powershell
cd D:\MyApps\CanStudio
.\publish.ps1                    # 框架依赖发布
.\publish.ps1 -SelfContained     # 自包含发布（目标机免装运行时）
.\publish.ps1 -OutDir D:\CanStudio   # 换输出目录
```

手动执行等价命令：

```powershell
cd D:\MyApps\CanStudio

# 编译（中间产物在 bin\Release\net8.0-windows\，仅供调试，不要直接分发）
dotnet build -c Release

# 发布到 C:\Toolx\CanStudioApp\ 目录（可直接运行/分发）
dotnet publish -c Release -o C:\Toolx\CanStudioApp
```

发布前如果 `C:\Toolx\CanStudioApp\CanStudio.exe` 正在运行，需要先关掉，否则会报文件被占用：

```powershell
Get-Process CanStudio -ErrorAction SilentlyContinue | Stop-Process -Force
dotnet publish -c Release -o C:\Toolx\CanStudioApp
```

### Visual Studio 2022

1. 打开 [CanStudio.csproj](CanStudio.csproj)；
2. 配置选 `Release`、平台 `x86`（项目已固定 `<PlatformTarget>x86</PlatformTarget>`，一般不用改）；
3. `F5` 调试运行，或右键“发布”输出到 `C:\Toolx\CanStudioApp\`。

---

## 3. 部署

### 方式 A：框架依赖发布（体积小，目标机需装运行时）

```powershell
dotnet publish -c Release -o C:\Toolx\CanStudioApp
```

1. 把整个 `C:\Toolx\CanStudioApp\` 目录拷到目标机（可任意路径）；
2. 目标机安装 **.NET 8 Desktop Runtime（x86）**；
3. 双击 `C:\Toolx\CanStudioApp\CanStudio.exe` 运行。

`C:\Toolx\CanStudioApp\` 目录里必须齐这些东西（`publish` 会自动带上）：

```
C:\Toolx\CanStudioApp\
├─ CanStudio.exe                    主程序
├─ CanStudio.dll / *.json / *.pdb   程序集与配置
├─ ControlCAN.dll                   厂商设备库（32 位，必需）
├─ Microsoft.VC90.CRT\              VC2008 运行库（私有部署，必需）
├─ Microsoft.VC90.MFC\
├─ panel.sample.json                控制面板示例
└─ devices\USBCAN-sample.json       设备配置示例（必须复制改名/改参数后才能用，见 5.5）
```

### 方式 B：自包含发布（目标机免装运行时）

```powershell
dotnet publish -c Release -r win-x86 --self-contained true -o C:\Toolx\CanStudioApp
```

产物约大 70MB，但目标机不需要装 .NET 运行时，适合给现场/测试同事直接使用。

---

## 4. 快速上手

> **首次运行前请先准备设备配置**：把 `C:\Toolx\CanStudioApp\devices\USBCAN-sample.json` 复制一份并改名成你的设备名（如 `USBCAN-II.json`），按实际硬件改 `type / index / bitrate`；不改的话程序会按默认 500 kbps 新建一份配置，可能连不上/收不到报文（详见第 5.5 节）。

1. 顶部选择设备（`USBCAN-II`）→ 点 **Attach**，通道速率按需选（默认 500 kbps / 正常模式）；
2. 左侧三个页签互斥，同一时刻只有一页在向总线发送：
   - **手动触发**：公共 `通道 / 类型 / DLC` + 若干“消息组”，每组配 `帧ID + 数据 + 模式（单次/循环/随机）+ 参数`；`触发` 后按钮变 `停止`，右侧 `成功/已发` 统计；
   - **录制回放**：选择 CSV（或 `上次录制`），设通道/倍速/循环，`开始` 回放；
   - **程序回放**：按 `C:\Toolx\CanStudioApp\programplay\*.json` 的步骤编排发送（当前为占位说明，下一阶段实现）。
3. 右侧接收列表：`方向`（全部/RX/TX）、`显示`（全部帧 / 合并同 ID / 只显示变化）、`ID 过滤`（逗号=或、`X/*/?` 通配一位十六进制、`a~b` 范围）、`关注` 气泡、`保留` 条数、`跟随最新`、`暂停/继续`、`清空`、`开始录制`、`导出 CSV`；
   - **合并同 ID**：每个 方向+通道+ID 只占一行，`次数` 累加出现次数、`周期` 显示距上一条的毫秒间隔（看周期抖动）；
   - **只显示变化**：数据没变的重复帧不再入列表（周期帧刷屏时最有用）；
4. 接收列表左键点某条 → 下方分屏“快照”窗口显示该条上下各 10 条（列表继续滚动）；右键关闭快照并回到底部跟随；
5. 列表“来源”列用颜色区分发送来源：**手动=蓝**、**录制回放=橙**、**程序回放=紫（预留）**、**命中预期回复=红**；
6. 状态栏：`CH1 RX/TX | CH2 RX/TX | 合计`，后面是每通道 `帧/秒`、`负载 %` 和本次运行的峰值负载（≥40% 变橙色、≥70% 变红色）。

---

## 5. 配置文件与数据文件

均为 UTF-8。相对路径都相对 `CanStudio.exe` 所在目录。

### 5.1 发送配置 `trans_config.current.json`（导入用）

点“导入配置”读取，格式示例：

```json
{
  "Channel": 1,
  "Type": 1,
  "Dlc": 8,
  "Groups": [
    { "Id": "18FF0001", "Data": "00 11 22 33 44 55 66 77", "Mode": 1, "Count": 5, "Interval": 200 }
  ],
  "Expectations": [
    { "Id": "18FF0003", "Group": 0, "Window": 500 }
  ]
}
```

- `Type`：0 标准数据帧 / 1 扩展数据帧 / 2 标准远程帧 / 3 扩展远程帧；
- `Mode`：0 单次 / 1 循环 / 2 随机（随机再带 `Dist` 与分布参数）；
- `Window`：预期回复的检查窗口（毫秒，200/500/800）。

“导出配置”写到 `trans_config.export.json`（每次覆盖），**不会**改 `trans_config.current.json`。

### 5.2 录制文件 `record.current.csv`（录制回放用）

“开始录制”只记录**手动触发页发出**的帧，停止时保存：

```csv
dt_ms,ch,id,ext,rtr,dlc,data
0,1,18FF0001,1,0,8,00 11 22 33 44 55 66 77
12,1,18FF0002,1,0,8,AA BB 00 00 00 00 00 00
```

- `dt_ms`：与上一帧的间隔（毫秒）；`ch`：1/2；`ext`/`rtr`：0/1；
- 回放时通道统一用界面里选的通道，文件里的 `ch` 仅作记录；
- 回放器同时兼容接收列表“导出 CSV”的格式（`Time,Channel,Dir,Type,Id,Dlc,Data`，按时间列自动算间隔）。

### 5.3 程序回放 `C:\Toolx\CanStudioApp\programplay\*.json`（规划中）

思路与手动页的“组 + 模式”一致，外加顺序/延迟/嵌套循环：

```json
{
  "version": 1,
  "name": "上电流程",
  "channel": 1,
  "type": "ext",
  "dlc": 8,
  "loop": 1,
  "steps": [
    { "delay": 100 },
    { "id": "18FF0001", "data": "00 11 22 33 44 55 66 77", "mode": "single" },
    { "id": "18FF0002", "data": "AA BB", "mode": "cycle", "count": 5, "interval": 200 },
    { "loop": 3, "steps": [ { "id": "18FF0010", "data": "01" }, { "delay": 50 } ] }
  ]
}
```

### 5.4 控制面板 `panel.json` 与信号库 `signals.json`

“控制面板”页支持三种面板格式，载入时自动识别：

**A. 画布式（vSpy 风格，推荐）**：根节点有 `buttons` 数组，按绝对坐标摆放。

```json
{
  "panel": "GX26面板",
  "grid": { "snap": true, "show": true, "step": 20 },
  "buttons": [
    {
      "name": "MenuUp", "label": "菜单上", "type": "button",
      "x": 10, "y": 10, "w": 120, "h": 40,
      "binding": { "can_id": "0x18FF61D0", "signal": "ICSwt_MenuUp" },
      "props": { "mode": "hold", "action": "signal", "on_value": 1.0, "off_value": 0.0 }
    }
  ]
}
```

- `x / y / w / h`：画布坐标（像素），`grid.step` 是背景网格间距；
- `binding.can_id`：报文 ID（十六进制，可带 `0x`），大于 0x7FF 自动按扩展帧；
- `binding.signal`：信号名，必须在信号库里能找到，否则该按钮置灰；
- `props.on_value / off_value`：按钮“发送中”写入的值和“空闲”时的值（面板里 `mode: hold/toggle` 已不影响行为，所有按钮统一按点击式发送）；
- 面板只描述“按哪个键、改哪个信号”，**具体改哪几个位由信号库决定**。

**B. 分组式（旧格式）**：根节点有 `groups`，按钮里直接写 `id` + `data` 字节，见 `panel.sample.json`。

**C. 分页式（直接选 vSpy 3 工程）**：工具栏“载入面板…”里选 `.vs3` 文件即可。程序只取里面的**面板**：每个 Dialog 转成一页（根节点 `pages`，页内按钮沿用 vs3 的绝对坐标），写到 vs3 同目录的 `xxx.panel.json`（目录不可写时写到程序目录），再按这个 json 载入。按钮上的信号名**原样保留** vs3 里的写法，信号定义不从这里来——绑定走下一节的信号库，按“报文 ID + 信号名”精确匹配，匹配不到的按钮置灰。

**信号库 `signals.json`** —— 就是“把协议文档当 DBC 用”的那一层，也可以**直接选协议矩阵 Excel**（`.xlsx` / `.xlsm`）：程序只取名称以“报文”结尾的工作表（如「中控发送报文」+「中控接收报文」）合并，按模板列位读取（A 报文名、C 报文标识符、F 周期、G 长度、H 信号名、I 描述、K 起始位 0-63、N 信号长度、P 精度、Q 偏移量、AA 信号值描述），生成同名 `xxx.signals.json` 放在 Excel 同目录再读入；“刷新界面”会重新转换，所以改完 Excel 点刷新即可生效。

**启动自动载入**：程序启动时会自动载入程序目录下的 `panel.json` + `signal.json`。找不到这两个固定名时退一步：面板取目录里唯一的 `*.panel.json`，信号库优先取与面板同名的 `X.signals.json`（例如 `GX26.panel.json` 配 `GX26.signals.json`）；两者都不存在或读取失败时只给状态栏提示，不弹窗，仍可手动点“载入面板…”/“载入信号库…”。

```json
{
  "name": "GX26 信号库",
  "messages": [
    {
      "id": "0x18FF61D0", "name": "Can_button", "dlc": 8, "cycle_ms": 200,
      "signals": [
        { "name": "ICSwt_MenuUp", "byte": 3, "bit": 4, "length": 3,
          "values": { "0": "Off", "1": "短按", "2": "长按" } }
      ]
    }
  ]
}
```

字段说明：

| 字段 | 含义 |
|---|---|
| `byte` + `bit` | 按协议文档习惯填写：`byte` 从 1 开始，`bit` 从 1 开始（bit1 = 该字节最低位），程序自动换算成 DBC 位编号 |
| `start_bit` | 也可以直接写 DBC 位编号（替代 `byte`+`bit`） |
| `length` | 信号位宽 |
| `byte_order` | `intel`（默认，小端）或 `motorola`（大端，`start_bit` 为最高位） |
| `factor` / `offset` | 物理值 = 原始值 × factor + offset，面板里的 `on_value` 按物理值给 |
| `values` | 原始值到文字的对照，仅用于提示 |

行为约定（开始/停止驱动的心跳式发送，载入面板后不会自动发帧）：

- 每个报文 ID 在内存里维护一份 8 字节“影子”数据，多个按钮改同一帧的不同位互不覆盖；
- **载入面板后什么都不发**。点“开始”后，**当前 tab 页**涉及到的所有报文按各自在信号库里定义的 `cycle_ms` 周期、以**全 0** 起持续发送（相当于给整页信号做保持 0 的心跳）；
- 再点一次（“停止”）即停发全部报文，并把长按 / 锁存 / 脉冲状态全部清回 0；切页时只发当前页，上一页停掉、新页从全 0 重新开始；
- 按钮触发方式由面板定义（`props.mode` 为 `toggle` 即 toggle；否则 `on_value` 是信号表里的“长按值”（一般 2）按**长按**，其余按**单次**）：
  - **单次**：从该报文**下一个周期帧**开始置位，发满“单次帧数”（1 / 3 / 5，默认 1）帧后自动回 0；
  - **长按**：从下一个周期帧开始置位，发满“长按帧数”（100 / 200 / 300 / 400 / 500 / 不限，默认 100）帧后自动弹起；中途再点一次可立即松开；选“不限”则一直发到再点一次，按钮显示淡蓝色；
  - **toggle**：点一下锁存该值，之后每帧都带这个值；再点一次恢复原值；
- 同一个报文的多个按钮**合并成一帧**发送（各占各自的位），一个报文只走一个周期；归并优先级：单次脉冲 > 长按 > toggle > 空闲(0)；
- 工具栏“全部复位”：每个报文先发 **5 帧全 1**（`FF`），再发 **5 帧全 0**；开始状态下之后继续按周期发 0，停止状态下发完就停住；
- 工具栏“保存状态 / 载入状态”：保存的是**当前页正在长按 / 已锁存的按钮组合**（报文 ID + 信号名 + 类型 + 长按剩余帧数，存到 exe 同目录的 `panel_state.json`）；载入后恢复这些状态（开始状态下立即按新状态发送）；
- 工具栏“刷新界面”：把磁盘上的信号库和面板 JSON **重新读一遍**（改完 json 不用重开程序），同时清空状态；
- 右侧“正在发送的帧”区（占面板页右边 1/5）：有非 0 数据（或按钮在按/锁存/脉冲）的帧常驻在最上面；每次点击会在该 ID 卡片下面挂一条事件行，**5 秒后消失**；帧数据里非 0 的字节（被置位的位）标蓝；
- 未绑信号的固定帧按钮（vs3 的 TxButton）：点一次直接发一帧，**不受开始/停止管理**；
- 周期帧不回显、不录制；复位帧会回显并录制；
- 未在信号库里找到的信号，按钮显示为灰色不可点，状态栏会提示可用 / 未匹配数量；
- 状态栏计数器按通道分组显示（`CH1 RX/TX | CH2 RX/TX | 合计`），方便确认帧到底发到哪一路。

`samples`：`C:\Toolx\CanStudioApp\panel.canvas.sample.json` + `C:\Toolx\CanStudioApp\signals.sample.json`（小样例，位定义仅示意）；`C:\Toolx\CanStudioApp\GX26.panel.json` 是实际 GX26 面板（由 `Gx26.vs3` 导出的分页面板），信号库请用协议矩阵 `D760 GX中控屏通讯协议-20260714.xlsx` 现场转换（40 帧 / 287 个信号）。

> 信号库以协议矩阵 Excel 为准；vs3 工程只是全集、并非本产品专用，所以**不从 vs3 取信号**。vs3 导出的面板里存的是旧版中文信号名（如 `影音娱乐-音量+`，位布局也和协议版不同），和协议英文名（`Muisc_VolUp_Plus`）精确匹配不上时按钮会置灰，属于预期，需要按协议名手工改 `binding.signal` 或者另做一张对照表。

### 5.5 设备配置 `devices\<设备名>.json`

程序按“**设备名 = 文件名**”读取设备配置：Attach 时用检测到的设备名去找 `devices\<设备名>.json`；文件不存在就按默认值新建一份并写盘（例如本机设备叫 `USBCAN-II`，对应 `devices\USBCAN-II.json`）。

仓库里只放了一份示例 [Templates/USBCAN-sample.json](Templates/USBCAN-sample.json)（发布时会拷到 `C:\Toolx\CanStudioApp\devices\USBCAN-sample.json`），**它不能直接使用**，原因有三：

1. **文件名必须等于你的设备名**。示例叫 `USBCAN-sample.json`，程序不会去读它，而是给你新建一个 `<你的设备名>.json`（默认 500 kbps、正常模式），所以改之前要先把它**复制一份并改名**成 `<你的设备名>.json`（例如 `USBCAN-II.json`）；
2. **`type` / `index` 是硬件相关的**。示例里的 `type: 4`、`index: 0` 只是 USBCAN-II 的常见取值，换设备型号或插了多台时，这两个值不一样；
3. **通道速率/模式/滤波要按你的总线来**。示例写的是 500 kbps / normal / 不滤波，如果实际总线是 250 kbps、或另一路要听总线，必须在文件里改，否则收不到正确报文。

正确做法（发布后的 `C:\Toolx\CanStudioApp\` 目录里）：

```text
C:\Toolx\CanStudioApp\devices\
├─ USBCAN-sample.json   ← 示例（留作参考，程序不会读）
└─ USBCAN-II.json       ← 复制示例改名成你的设备名，再按实际硬件改参数
```

各字段含义：

| 字段 | 说明 |
|---|---|
| `name` | 设备名，必须与文件名一致 |
| `type` | ControlCAN 设备类型（USBCAN-II 通常为 4） |
| `index` | 同型号第几台，从 0 开始 |
| `channels[].index` | 通道号 1/2 |
| `channels[].enabled` | 是否启用该通道 |
| `channels[].bitrate` | 波特率文本，如 `500 kbps`、`250 kbps`、`1 Mbps` |
| `channels[].mode` | `normal` / `listen`（只听） 等 |
| `channels[].filterEnabled` / `accCode` / `accMask` | 硬件验收滤波，默认关闭 |

改完保存后再启动（或重新 Attach）程序，顶部状态栏会显示“已载入设备配置：<文件名>”。

### 5.6 标定表 `calibration.xml` 与安全访问（「标定参数」页）

「标定参数」页直接按厂商标定工程的参数清单读/写 DID，随程序发布一份 `calibration.xml`（源自 `D760_IVI_IC_CAL_V1.0.10.xml`，269 个参数、6 组：BASE / CHECK / EOL / GEAR / FunctionBLocks / IOCtrl），启动时自动载入，也可以点「导入标定表…」换别的车型。

页面默认参数就是标定工具的配置（`ProjectConfig/TVII标定专用.xml`）：

| 项 | 默认值 | 说明 |
|---|---|---|
| 请求 / 响应 ID | `18DA17F9` / `18DAF917` | 29 位扩展帧，`18DA` + 目标 `F9` + 测试仪 `17` |
| 波特率 | 500 kbps | 与设备通道配置一致 |
| 会话 | `10 03` 扩展会话 | 「一键解锁」第一步 |
| 安全访问 | `27 07` 取种子、`27 08` 送密钥 | level 7，种子 4 字节、密钥 16 字节（ISO-TP 多帧） |
| 工具 ID | `00F1` | 算法要求密钥里带 `0x00F1` 标识 |

「一键解锁」= `10 03` → `27 07` → 本地算密钥 → `27 08`。密钥算法是 **TEA-32**（厂商 `encryption.c`）：明文块 `[种子(4B) | 0x00F1xxxx | 0 | 0]`，前 8 字节与后 8 字节各用同一套 128 位密钥加密，输出 16 字节大端。level 7 密钥表 `17026870 67868467 58605A63 58585301`（level 5 编程用 `…59594A43 544A5802`，本车型 ECU 实际未启用）。

读写规则：`22 DID` 读（一次只带一个 DID），`2E DID + 数据` 写（必须已解锁）；界面里“写入值”支持十进制、`0x` 十六进制、`空格分隔的十六进制字节`、`竖线分隔的字节表`（如 `0|1`）。写入后会自动回读校验，状态列显示 `写入OK` / `回读不一致` / `NRC xx`。

注意：ECU 的 `S3=5s`，会话超时后会退回默认会话并重新上锁，所以「读取全部」期间每 2 秒自动补一帧 `3E 80` 保持会话；中途点「停止」会立刻中断。

---

## 6. 目录结构

```
CanStudio/
├─ CanStudio.ico            应用图标（嵌入 exe + 窗口标题栏/任务栏）
├─ App.xaml(.cs)            程序入口、全局异常兜底（写 crash.log）
├─ MainWindow.xaml(.cs)     主界面：收发页、UDS、控制面板、关于
├─ MainWindow.Calibration.cs 「标定参数」页：27 解锁（TEA）、22 读、2E 写与回读校验
├─ MainWindow.Diagnostics.cs 「分析仪诊断」页（板卡信息 / 环回 / 波特率侦测）
├─ Controls/                SendGroupPanel（发送组）、SuggestBox（带历史的输入框）
├─ Can/                     CanFrame、CanDevice、IdFilter、PlaybackFile、UdsClient、UdsSecurityAccess（TEA 密钥）、CalibrationParam
├─ Devices/                 设备描述与 USBCAN 适配（DeviceProfile 读写 devices\*.json）
├─ Templates/USBCAN-sample.json 设备配置示例（csproj 里 Link 到发布目录的 devices\）
├─ Interop/                 ControlCAN.dll P/Invoke 封装
├─ Panel/                   控制面板构建
├─ Microsoft.VC90.CRT/MFC/  VC2008 私有程序集（运行必需）
├─ ControlCAN.dll           厂商 32 位库（必需）
├─ publish.ps1              一键发布脚本（输出到 C:\Toolx\CanStudioApp）
└─ panel.sample.json        控制面板示例配置
```

仓库外的发布目录（可运行程序）：

```
C:\Toolx\CanStudioApp\         ← dotnet publish / publish.ps1 的输出，不进 git
├─ CanStudio.exe               双击即可运行
├─ devices\                    设备配置（每台机器自己生成，不随仓库走）
├─ trans_config.current.json   发送配置
├─ GX26.panel.json / GX26.signals.json 等面板与信号库（发布时从 Templates 拷入）
└─ record.current.csv / crash.log 等运行时数据
```

构建产物 `bin/`、`obj/`、录制/导出数据均已在 [.gitignore](.gitignore) 中排除；发布目录本身在仓库外，天然不会被提交。

---

## 7. 常见问题

| 现象 | 原因 / 处理 |
|---|---|
| `Attach` 后提示找不到设备 | 确认设备驱动已装、USB 已插好；确认程序是 x86 版本 |
| 发送失败：通道未启动 | 先 Attach，并在顶部把对应通道打开且速率与总线上其他节点一致 |
| `dotnet publish` 报文件被占用 | 先 `Get-Process CanStudio | Stop-Process -Force` 再发布 |
| 双击 exe 报缺少 .NET | 装 .NET 8 Desktop Runtime **x86**，或改用自包含发布（第 3 节方式 B） |
| 界面报错弹窗“操作失败” | 详情见 `C:\Toolx\CanStudioApp\crash.log`，附带完整异常堆栈 |
