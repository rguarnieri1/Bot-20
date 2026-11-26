# Ottimizzatore: esegue backtest in parallelo con varianti di parametri (--set) e stampa P&L su train e test.
# Uso: powershell -File opt.ps1 -Variants "RewardRisk=1.5","RewardRisk=3" [-Base "A=1,B=2"] [-Par 6]
param(
    [string[]]$Variants,
    [string]$Base = "",
    [int]$Par = 6,
    [string]$Exe = "$env:TEMP\bot20opt\20 - Ita Swing trading shorts.dll",
    [string]$Symbols = "$env:TEMP\bot20opt\symbols.txt",
    [string]$TrainFrom = "2018-11-26", [string]$TrainTo = "2022-12-31",
    [string]$TestFrom = "2023-01-01", [string]$TestTo = "2026-11-24",
    [string]$Out = "$env:TEMP\bot20opt\results.csv"
)
$ErrorActionPreference = "Continue"
function Combine($a, $b) { if ($a -and $b) { "$a,$b" } elseif ($a) { $a } else { $b } }
$jobsSpec = @()
foreach ($v in $Variants) {
    foreach ($per in @(@("train", $TrainFrom, $TrainTo), @("test", $TestFrom, $TestTo), @("full", $TrainFrom, $TestTo))) {
        $jobsSpec += [pscustomobject]@{ Variant = $v; Period = $per[0]; From = $per[1]; To = $per[2] }
    }
}
$script = {
    param($exe, $symbols, $set, $from, $to)
    $dir = Split-Path $exe
    $ba = @($exe, "--backtest-real", $from, $to, "--symbols", $symbols)
    if ($set) { $ba += @("--set", $set) }
    $txt = & dotnet @ba 2>&1 | Out-String
    $get = { param($pat) $m = [regex]::Match($txt, $pat); if ($m.Success) { [decimal]::Parse($m.Groups[1].Value.Replace('.', '').Replace(',', '.'), [Globalization.CultureInfo]::InvariantCulture) } else { $null } }
    [pscustomobject]@{
        Pnl = & $get 'P&L netto totale: .(-?[\d\.,]+)'
        Trades = & $get 'Trade chiusi: (\d+)'
        Pf = & $get 'Profit Factor: (-?[\d\.,]+)'
        Win = & $get 'Win Rate: (-?[\d\.,]+)'
        Dd = & $get 'Drawdown massimo del P&L \(a valore di mercato\): .(-?[\d\.,]+)'
    }
}
$running = @(); $results = @()
$queue = [System.Collections.Queue]::new($jobsSpec)
while ($queue.Count -gt 0 -or $running.Count -gt 0) {
    while ($queue.Count -gt 0 -and $running.Count -lt $Par) {
        $s = $queue.Dequeue()
        $set = Combine $Base $s.Variant
        $j = Start-Job -ScriptBlock $script -ArgumentList $Exe, $Symbols, $set, $s.From, $s.To
        $running += [pscustomobject]@{ Job = $j; Spec = $s }
    }
    Start-Sleep -Milliseconds 500
    foreach ($r in @($running)) {
        if ($r.Job.State -ne 'Running') {
            $o = Receive-Job $r.Job; Remove-Job $r.Job
            $results += [pscustomobject]@{ Variant = $r.Spec.Variant; Period = $r.Spec.Period; Pnl = $o.Pnl; Trades = $o.Trades; Pf = $o.Pf; Win = $o.Win; Dd = $o.Dd }
            $running = @($running | Where-Object { $_ -ne $r })
        }
    }
}
$rows = foreach ($g in $results | Group-Object Variant) {
    $t = $g.Group | Where-Object Period -eq train; $e = $g.Group | Where-Object Period -eq test; $f = $g.Group | Where-Object Period -eq full
    [pscustomobject]@{ Variant = $g.Name; TrainPnl = $t.Pnl; TrainN = $t.Trades; TrainPF = $t.Pf; TestPnl = $e.Pnl; TestN = $e.Trades; TestPF = $e.Pf; FullPnl = $f.Pnl; FullN = $f.Trades; FullPF = $f.Pf; FullWin = $f.Win; FullDD = $f.Dd }
}
$rows | Sort-Object { [decimal]$_.FullPnl } -Descending | Format-Table -AutoSize | Out-String -Width 250
$rows | Export-Csv $Out -NoTypeInformation -Append -Encoding utf8
