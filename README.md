# TierHatch

Windows 上把 EasyTier 组网和跨机剪贴板、文件投送合成一个客户端。

与 Tailscale 系产品最大的区别在这里：**没有账号，也没有登录。** EasyTier 的身份就是「网络名 + 网络密钥」，
没有第三方要你授权，所以一串连接码可以同时带上组网参数与通道参数——对端粘一次，组网和配对一起完成。

> 非 EasyTier 官方产品，与其无关联。仓库不含 EasyTier 二进制，构建时按固定版本与 SHA256 从上游取回（见「构建」）。

## 它做什么

- **文本：复制即同步。** 在任意一台复制文字，对端剪贴板直接变成这段文字，不需要确认，也没有历史面板。
- **文件与图片：拖一下、点一台。** 把文件拖到右缘悬浮条，弹出在线设备列表，点哪台就发哪台。
  对端自动接收入内部缓存（`%LOCALAPPDATA%\TierHatch\cache`，只留最近一条，新的顶掉旧的），
  悬浮条随即亮起呼吸灯。
- **领取只需单击。** 在接收端单击悬浮条（或左键点托盘图标），刚收到的文件就进了剪贴板文件列表，
  到任意文件夹 Ctrl+V 即可，灯随之熄灭；接收完成的那条气泡点开，就是缓存里文件所在的文件夹。
- **两种角色。** 一台设为服务端（默认监听 8788），其余作为客户端指向它的地址与端口；
  同一虚拟网内也可直连。

## 连接码

```
tierhatch://10.241.0.1:8788?pwd=密码&net=网络名&sec=网络密钥&sp=tcp%3A%2F%2F节点%3A11010&ip=10.241.0.2&sub=10.241.0.0%2F24
```

一次粘贴，服务端会解析出：

| 字段 | 含义 |
| --- | --- |
| `pwd` | 传输通道密码 |
| `net` / `sec` | EasyTier 网络名与网络密钥，组网的唯一身份 |
| `sp` | 共享节点（可多个），用于打洞和中继 |
| `ip` / `sub` | 本机在虚拟网里应取的地址与网段 |

因为是单人多设备的使用场景，这串码按私密信息对待：转发给别人等于把网络交出去。

## 常驻形态

托盘常驻一个图标，屏幕右缘一条悬浮条：闲置时折叠成 7px 宽的竖条，鼠标扫过整块滑出到 46px；
上下拖动可以换高度并记住；右键就地弹出菜单，不用跑去通知区域。

连通状态在两处同时可见，且读的是同一组色值（`StatusPalette.cs`）：

- 折叠时整条的颜色
- 展开时纸面右下角那个点

绿 = 在线，红 = 断开，橙 = 正在连（最多挂十秒，之后转红，避免"一直在连"这种假状态）。

## 数据在哪

- `%APPDATA%\TierHatch`：`config.json`、`easytier.json`、`dock.json`（悬浮条位置）、`Received`
- `%LOCALAPPDATA%\TierHatch\cache`：投送的文件先落这里，领走后清空
- `%TEMP%\tierhatch-easytier.log`：组网内核输出

## 与 ClipHatch 并存

ClipHatch 走 Tailscale，TierHatch 走 EasyTier，两者端口与前缀都错开（8787 / 8788，`cliphatch://` / `tierhatch://`），
可以装在同一台机器上同时运行。存量连接码若是 `tailclip://` 或 `cliphatch://`，TierHatch 会明确告知前缀不对，而不是静默失败。

## 构建

```bash
./tools/build-installer.sh          # Linux / macOS，需要 makensis 与 .NET 8 SDK
./tools/build-installer.ps1         # Windows
```

不想装环境就直接推标签：`git tag v1.0.2 && git push --tags`，GitHub Actions 会构建并把安装包挂到同名 Release 上。
流程见 `.github/workflows/build.yml`，也可以在 Actions 页面手动触发，只产 artifact。

产物在 `out/TierHatch-1.0.0-win-x64-setup.exe`。脚本从 EasyTier 官方 release 取回指定版本的
`easytier-core.exe`、`easytier-cli.exe`、`wintun.dll` 等运行必需文件，逐个比对 SHA256；版本或哈希不符会直接失败，
不会产出"本地能跑、别人装不上"的包。

安装器不注册系统服务，也不建计划任务：`easytier-core.exe` 由主程序作为子进程托管，退出即收。

## 许可证

MIT（见 `LICENSE`）。随包分发的 EasyTier 二进制是 LGPL-3.0，许可证原文放在安装目录 `EasyTier/LICENSE-EasyTier.txt`。