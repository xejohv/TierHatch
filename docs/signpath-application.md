# SignPath Foundation 申请材料（直接复制）

申请入口：https://signpath.org/apply

需要你自己提交，因为身份核验只能由本人完成。下面是照着填的内容。

## 项目信息

- Repository: `https://github.com/xejohv/tierhatch`
- License: MIT（仓库根目录 `LICENSE`，已在仓库中）
- Project type: 个人开源项目，非商业，无付费版本、无公司主体
- Artifact: Windows NSIS installer（`.exe`），一个主程序 + 一个安装包
- Build system: GitHub Actions（`.github/workflows/build.yml`，模板见 `docs/ci-build.yml`）

## 描述（可直接粘贴，英文）

> TierHatch is a personal, non-commercial Windows client that combines Tailscale networking with
> cross-machine clipboard and file transfer. It's MIT licensed, has no paid tier and no company
> behind it; I build and use it for my own machines and publish it for anyone who finds it useful.
> The release artifact is a single NSIS installer built from source in GitHub Actions, and the
> build is reproducible from the repository alone. I'm applying for free code signing so the
> installer stops showing "Unknown publisher" to people who download it.

## 审核通过后

拿到三个值：`organization-id`、`project-slug`、`signing-policy-slug`，以及一个 API token
（存成仓库的 `SIGNPATH_API_TOKEN` secret）。把这三个值发给我，我把签名步骤接进构建，
之后每次发版由 SignPath 签，私钥不需要落在你的机器上。

## 如果没通过

保持未签名。此时唯一能做的可信度补偿是把 `SHA256SUMS.txt` 和安装包一起放上 Release，
README 里已经写了核对方法（`certutil -hashfile ... SHA256`）。
