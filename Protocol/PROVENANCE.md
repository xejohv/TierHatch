# SecureInputProtocol.cs 来源

本目录下的 `SecureInputProtocol.cs` 是随仓库携带的副本（vendored），不是子模块，
也不是构建时从外部目录引用。

| 项 | 值 |
|---|---|
| 上游仓库 | https://github.com/qiudaomao/clipboardSync |
| 上游路径 | `win/Shared/SecureInputProtocol.cs` |
| 收录提交 | `23d7658`（2026-10-08，Bump macOS version to v0.2.4） |
| 收录时 SHA-256 | `6279e5b7bb39048a27b114be0b7961125118b7218a47aa0816e74da7a513511f` |

## 为什么是副本而不是引用

构建时用路径引用外部仓库，会让单独 clone 本仓库的人无法编译；git submodule 对路人同样
不友好（`clone` 忘记 `--recursive`、GitHub 源码 zip 不含子模块内容，都会导致缺文件）。
这份协议文件只有一百余行，复制一份的维护成本低于上述两种方案的构建成本。

## 上游更新时怎么做

```
pwsh tools/sync-protocol.ps1            # 从默认位置（win/Shared）拉取并显示差异
pwsh tools/sync-protocol.ps1 -Check     # 只比较，不改文件；有差异时返回退出码 1
pwsh tools/sync-protocol.ps1 -UpstreamPath <另一个检出目录>\SecureInputProtocol.cs
```

脚本只覆盖这一个文件，并打印新旧 SHA-256 与逐行差异。看完差异再提交——协议文件属于
线协议，改动会影响与已安装旧版本的兼容性，不应无条件跟随。

## 命名空间说明

文件内的 `namespace ClipboardSync.WindowsInput` 是刻意保留的：它标识的是线协议血统，
不是产品名。产品对外已统一为 TierHatch，但改这个命名空间会让本副本与上游产生无意义的
永久差异，每次同步都要手工合并。
