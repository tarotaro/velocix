<#
.SYNOPSIS
    VELOCIX — nic-inventory.ps1 JSON 2 件（サービス停止前後）の比較 CLI（VELO-318）

.DESCRIPTION
    nic-inventory.ps1 -OutputDir が保存した JSON スナップショット 2 件を読み込み、
    lib/VelocixB5Evidence.ps1 の Compare-NicInventoryEvidence で項目単位に比較する。

    比較対象: 既定経路（DefaultRoutes）/ アダプター構成項目（Adapters）/
    DNS サーバーとその順序（DnsIPv4 / DnsIPv6）。安定識別子（InterfaceIndex / IfIndex）で照合し、
    行順の入れ替わりやトラフィックカウンターなどの差分は意図的に無視する。

    判定は項目ごとに Unchanged / Changed / Indeterminate の 3 値。
    取得失敗・データ欠落・曖昧な重複は一致 (Unchanged) として数えない。
    B5 の復元判定では、-BeforePath に停止直前ではなく「製品を起動する前の基準」を渡す。
    停止直前を渡すと、製品が加えて停止後も残った変更は差分に現れない。
    詳細な意味と除外項目は lib/VelocixB5Evidence.ps1 の .NOTES を参照。

    ⚠ このツールは B5 全体の合否を出力しない。判定対象は JSON の既定経路
    リストに載っている項目のみ。B5 の実機受入は
    docs/ACCEPTANCE_RUNBOOK.md セクション 6 の手順を参照のこと。

.EXAMPLE
    pwsh -File scripts/compare-nic-inventory.ps1 `
        -BeforePath .\inventory-before.json `
        -AfterPath  .\inventory-after.json

.NOTES
    終了コード（このツール独自 — B5 の合否判定ではない）:
      0 = 全項目 Unchanged（比較した範囲で差分なし）
      1 = Changed / Indeterminate が 1 件以上ある（要確認 — 変更または証拠不足）
      2 = 入力エラー（ファイルなし / JSON 不正 / 必須プロパティ欠落）

    エンコーディング: UTF-8 (BOM 付き) / LF — 日本語 Windows の PowerShell 5.1 で必要。

    作成: Qwen4-mac / 2027-01-02 (VELO-318)
#>

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$BeforePath,

    [Parameter(Mandatory = $true)]
    [string]$AfterPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

. (Join-Path $PSScriptRoot 'lib/VelocixB5Evidence.ps1')

# --- 入力検証（失敗時は終了コード 2） ---
if (-not (Test-Path -LiteralPath $BeforePath -PathType Leaf)) {
    Write-Host "エラー: Before ファイルが見つかりません: $BeforePath" -ForegroundColor Red
    exit 2
}
if (-not (Test-Path -LiteralPath $AfterPath -PathType Leaf)) {
    Write-Host "エラー: After ファイルが見つかりません: $AfterPath" -ForegroundColor Red
    exit 2
}

try {
    $beforeRaw = Get-Content -LiteralPath $BeforePath -Raw -Encoding UTF8
}
catch {
    Write-Host "エラー: Before ファイルを読み込めません: $($_.Exception.Message)" -ForegroundColor Red
    exit 2
}
try {
    $afterRaw = Get-Content -LiteralPath $AfterPath -Raw -Encoding UTF8
}
catch {
    Write-Host "エラー: After ファイルを読み込めません: $($_.Exception.Message)" -ForegroundColor Red
    exit 2
}

# 最上位が配列の JSON は、要素が 1 件だと ConvertFrom-Json の展開で正常な入力に見えてしまう
foreach ($pair in @(@('Before', $beforeRaw), @('After', $afterRaw))) {
    if (-not ([string]$pair[1]).TrimStart().StartsWith('{')) {
        Write-Host "エラー: $($pair[0]) ファイルが JSON オブジェクトではありません。" -ForegroundColor Red
        exit 2
    }
}

try {
    $before = $beforeRaw | ConvertFrom-Json
    $after = $afterRaw | ConvertFrom-Json
}
catch {
    Write-Host "エラー: JSON の解析に失敗しました: $($_.Exception.Message)" -ForegroundColor Red
    exit 2
}

foreach ($pair in @(@('Before', $before), @('After', $after))) {
    $label = $pair[0]
    $obj = $pair[1]
    if ($null -eq $obj) {
        Write-Host "エラー: $label JSON が空です。" -ForegroundColor Red
        exit 2
    }
    foreach ($prop in @('ComputerName', 'IncludeWifi', 'SampleIntervalSec', 'Adapters', 'DefaultRoutes')) {
        if ($null -eq $obj.PSObject.Properties[$prop]) {
            Write-Host "エラー: $label JSON に nic-inventory.ps1 の必須プロパティ '$prop' がありません — nic-inventory.ps1 -OutputDir の出力ではありませんか？" -ForegroundColor Red
            exit 2
        }
    }
}

Write-Host "=== nic-inventory JSON 比較 (VELO-318) ==="
Write-Host "Before: $BeforePath"
Write-Host "After : $AfterPath"
Write-Host ""

$result = Compare-NicInventoryEvidence -Before $before -After $after

$exitCode = 0
foreach ($item in $result.Items) {
    $color = 'Green'
    if ($item.Verdict -eq 'Changed') { $color = 'Yellow'; $exitCode = 1 }
    elseif ($item.Verdict -eq 'Indeterminate') { $color = 'Red'; $exitCode = 1 }
    Write-Host ("[{0}] {1} / {2}" -f $item.Verdict, $item.Domain, $item.Key) -ForegroundColor $color
    Write-Host ("        {0}" -f $item.Detail)
}

Write-Host ""
Write-Host ("Summary: Unchanged={0} / Changed={1} / Indeterminate={2}" -f `
    $result.Summary.Unchanged, $result.Summary.Changed, $result.Summary.Indeterminate)

if ($exitCode -eq 0) {
    Write-Host "比較した範囲で差分はありませんでした。" -ForegroundColor Green
}
else {
    Write-Host "差分または判定不能な項目があります（上記を参照）。" -ForegroundColor Yellow
}
Write-Host "注: このツールは B5 全体の合否ではありません。判定対象は JSON の既定経路リスト内の項目のみです。"

exit $exitCode