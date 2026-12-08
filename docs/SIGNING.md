# 代码签名

**决定：不购买证书。** 这个项目免费分享，不为分发付费；只走 SignPath Foundation（开源项目免费）。
审核不过就保持未签名，用 `SHA256SUMS.txt` 让下载者自行校验，并在 README 里明说会被 SmartScreen 拦一次。

当前所有安装包都**没有** Authenticode 签名。后果是：下载后 Windows SmartScreen 会拦一次
「未知发布者」，用户必须点「更多信息 → 仍要运行」；企业环境可能直接被策略拒绝。

仓库已经是 MIT 许可证，符合下面两家免费/低价方案的门槛。

## 方案 A：SignPath Foundation（开源项目免费，推荐）

给公开开源项目免费签 Windows 安装包，签名在它们的 CI 服务里完成，私钥不落到你手里。

1. 到 https://signpath.org/apply 提交申请，填：
   - 项目地址：`https://github.com/xejohv/tierhatch`
   - 许可证：MIT（仓库根目录 `LICENSE`）
   - 产物类型：Windows NSIS installer（exe）
   - 说明一句：个人的跨机剪贴板/文件同步工具，非商业，无付费版本
2. 审核通过后会拿到 `organization-id`、`project-slug`、`signing-policy-slug` 三个值（在 SignPath 后台可见）。
3. 把这三个值填进下面的工作流片段，追加到 `.github/workflows/build.yml` 的构建步骤之后：

```yaml
      - name: 上传待签产物
        uses: signpath/github-action-submit-signing-request@v1
        with:
          api-token: ${{ secrets.SIGNPATH_API_TOKEN }}
          organization-id: '<组织 id>'
          project-slug: 'tierhatch'
          signing-policy-slug: 'release-signing'
          artifact-configuration-slug: 'nsis-installer'
          github-artifact-id: '<上一步 upload-artifact 的 id>'
          wait-for-completion: true
          output-artifact-directory: 'out-signed'
```

4. 拿到签名后的 exe，再上传到 Release。签名后 SmartScreen 的「未知发布者」会消失，但
   信誉是累积的：新证书/新主体下载量少时仍可能出现「Windows 保护了你的电脑」，只是可以点「仍要运行」并显示发布者名称。

## 方案 B：Certum 开源代码签名证书（要花钱，已排除）

Certum 的 Open Source Code Signing 大约 €70/年，给开源项目用，证书进硬件/token。
流程：下单 → 身份核验 → 拿到证书 → 在构建机上用 `signtool sign /tr http://timestamp.digicert.com /td sha256 /fd sha256` 签 `TierHatch.exe` 与安装包。

优点是自己完全掌控；缺点是每年续费、换机器要迁证书。

## 方案 C：不签（SignPath 未通过时的落点）

只在自己三台机器之间用，SmartScreen 点一次就过，不构成问题。公开发布则会长期背着这个提示。

## 已就绪的部分

- `LICENSE`（MIT）已进仓库，安装器里也有一页许可证，`LegalCopyright` 已写成 `Copyright (c) 2026 xejohv`。
- 构建完全可复现（`tools/build-installer.sh`），签名可以放在构建之后的独立一步，不影响源码。
