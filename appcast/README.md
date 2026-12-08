# appcast

自动更新通过 NetSparkle 读取这里的 feed：`win-appcast.xml`（主）与 `win-appcast-mirror.xml`（jsDelivr 镜像）。
两者都必须是 Ed25519 签名过的 Sparkle appcast，公钥硬编码在 `WinUpdateController.cs`，签名用对应私钥完成。
私钥不在仓库内。

当前 1.0.0 仍未发布 feed，因此客户端启动时的更新检查会得到 404、静默跳过——不会误从别的项目拉包。
要开启自动更新，流程是：

1. 生成 Sparkle appcast（`<sparkle:version>` 用四段版本号，`<enclosure url>` 指向安装包直链）
2. 用私钥签名，把签名写进 `win-appcast.xml.signature`（或按 Sparkle 要求内嵌 `sparkle:edSignature`）
3. 提交本目录并推送，客户端下次检查即可看到

注意：`<sparkle:version>` 一旦低于已装版本，客户端不会提示更新；版本号规则要与 `TierHatch.csproj` 的 `Version` 保持一致。
