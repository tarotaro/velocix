# VELOCIX Windows実機受入ランブック

この文書は、コード・CI検証と、Windows 11 x64実機でしか確認できない受入ゲートを分離するための正本手順です。未実施の項目は成功扱いせず、`PASS` / `PARTIAL` / `FAIL` / `BLOCKED` を証跡付きで記録します。

## 安全条件

- Windowsの既定ルート、DNS、システムプロキシ、Firewall、ドライバーを変更しない。
- 管理者権限、MSIインストール、サービス登録、物理ケーブル操作、NIC無効化は、明示承認がある場合だけ実施する。
- 正式署名のないドライバーを本番Windowsへ導入しない。
- 測定先の許可、転送量、実行回数を事前に確認し、公開サーバーへ大量通信を行わない。
- 各ゲートの生ログ、JSON/CSV、コマンド、環境情報を `artifacts/` に保存する。

## 現在の判定

| ゲート | 判定 | 根拠 / 残条件 |
|---|---|---|
| ブラウザプロキシのTCP分散 | PASS | Chrome/Edge/curlで2NIC分散を確認済み |
| LAN内Webサーバーの2NIC合算 | PASS | 2NIC平均4,630.0Mbps、1NIC平均2,347.4Mbps、3回、比率1.97x |
| インターネット宛て合算 | PARTIAL | 宛先サーバー・経路の上限を分離できる安定した測定先が未確保 |
| G2 MSI/SCM/イベントログ/再接続 | BLOCKED | Windows実機での承認済みインストール操作が必要 |
| M1 download正本iperf3 | BLOCKED | LAN内10GbE受信側と正本測定環境が必要 |
| B1〜B8 長時間/NICフラップ/復旧等 | BLOCKED | Windows実機、時間、必要に応じた物理操作が必要 |
| G1正式署名 | BLOCKED | 署名証明書とリリース承認が必要 |
| G3 WFP live検証 | BLOCKED | G1・ドライバー承認・安全性レビューが前提 |

## 既に再現できるブラウザプロキシ確認

通常のインターネット宛ては、Windowsの設定を変えず、明示設定したアプリだけを対象にします。

```powershell
& ".\src\MultiLAN.Cli\bin\Release\net10.0\multilan.exe" `
  proxy --port 18080 --log proxy.jsonl --stats-interval 5
```

Chrome等に `socks5://127.0.0.1:18080` を明示設定し、`proxy.jsonl` で `route=accelerated` と複数NICの記録を確認します。停止は起動した画面で `Ctrl+C` です。

## LAN内合算のテスト専用確認

LAN宛ては通常除外です。許可済みのMac等に大容量Webサーバーを立て、測定時だけ `--allow-lan-for-testing` を指定します。

```powershell
& ".\src\MultiLAN.Cli\bin\Release\net10.0\multilan.exe" `
  proxy --port 18080 --allow-lan-for-testing --log proxy.jsonl
```

単一NICの比較プロキシは、対象NICのifIndexを指定して別ポートで起動します。

```powershell
& ".\src\MultiLAN.Cli\bin\Release\net10.0\multilan.exe" `
  proxy --port 18081 --nic-exact <ifIndex> --allow-lan-for-testing --log proxy-single.jsonl
```

同一URL・同一接続数・同一回数で `scripts/verify-browser-proxy.ps1` を実行し、アプリ転送量、平均、中央値、ばらつき、NIC別カウンター、Windows設定前後を保存します。2NICの結果だけ転送量が少ない場合や、同一モードの再試行が極端に変動する場合は、サーバー側制限として測定を無効扱いにします。

## ブロック解除の条件

`VELO-49` は、次の条件が揃ったゲートから順に `BLOCKED` を解除します。

1. 承認済みWindows 11 x64実機と物理NIC 2本以上を確保する。
2. M1用にLAN内10GbE受信側と測定ポートを確保する。
3. G2を実施する場合だけ、MSI・SCM・イベントログ・GUI再接続の操作承認を得る。
4. B1〜B8は、長時間運転やスリープ・NICフラップを実施できる時間帯と復旧手順を確保する。
5. G1/G3は、署名・ドライバー承認・安全性レビューが完了するまで実施しない。

環境が揃わない項目は、解除予定日を推測せず、必要条件とともに `BLOCKED` のまま記録します。
