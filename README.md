# velocix

VELOCIX Network Accelerator — Beyond the Single Link.
Windows 11 上で複数の物理 LAN アダプターを同時使用し、インターネット通信の合計スループットを向上させるネットワーク高速化アプリケーション。

![Windows CI](https://github.com/tarotaro/velocix/actions/workflows/windows-ci.yml/badge.svg)

## Build & Test

- 共通入口（ローカルと CI）: `scripts/build.ps1` — 詳細は `docs/BUILD_GUIDE.md`。
- CI: GitHub Actions「Windows CI」（`.github/workflows/windows-ci.yml`、windows-latest runner）。
- 実機帯域検証（`scripts/verify-bandwidth.ps1`）は CI の成功条件に含めない（Windows 11 実機 + LAN 内許可済み iperf3 サーバーが必要）。検証方針は `docs/VALIDATION_PLAN.md`。