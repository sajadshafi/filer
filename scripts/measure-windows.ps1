<#
Drives the real Windows app through UI Automation and measures it against docs/adr/0010-resource-budget.md:
idle, during a transfer from tests/interoperability/peer.py on the same PC, and after it.
Run with Windows PowerShell 5.1 from the repository root, after a Release build of Filer.Windows.
#>
param([int]$SizeMB = 2000, [int]$Count = 1, [string]$Screenshots)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes, System.Drawing
Add-Type -ReferencedAssemblies System.Drawing @'
using System; using System.Collections.Generic; using System.Diagnostics; using System.Runtime.InteropServices; using System.Threading;
public static class Probe {
  [DllImport("user32.dll")] static extern IntPtr SendMessageTimeout(IntPtr h, uint m, IntPtr w, IntPtr l, uint f, uint t, out IntPtr r);
  [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr h, IntPtr dc, uint f);
  [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
  public struct RECT { public int L, T, R, B; }
  static volatile bool run; static Thread thread; static List<double> ms;
  // How long the UI thread takes to answer an empty message: the delay a click would feel.
  public static void Start(IntPtr h) { ms = new List<double>(); run = true; thread = new Thread(() => { while (run) {
      var w = Stopwatch.StartNew(); IntPtr r; SendMessageTimeout(h, 0, IntPtr.Zero, IntPtr.Zero, 0, 10000, out r);
      ms.Add(w.Elapsed.TotalMilliseconds); Thread.Sleep(15); } }); thread.Start(); }
  public static double[] Stop() { run = false; thread.Join(); ms.Sort(); return new[] { ms[ms.Count/2], ms[(int)(ms.Count*0.99)], ms[ms.Count-1], ms.Count }; }
  public static void Shot(IntPtr h, string path) { RECT r; GetWindowRect(h, out r);
    using (var b = new System.Drawing.Bitmap(r.R-r.L, r.B-r.T)) { using (var g = System.Drawing.Graphics.FromImage(b)) { var dc = g.GetHdc(); PrintWindow(h, dc, 2); g.ReleaseHdc(dc); } b.Save(path); } }
}
'@
$work = Join-Path $env:TEMP "filer-measure-$PID"
New-Item -ItemType Directory "$work\state", "$work\inbox" | Out-Null
@{ DeviceName = 'Measured PC'; DownloadFolder = "$work\inbox" } | ConvertTo-Json | Set-Content "$work\state\settings.json" -Encoding ascii
$bytes = New-Object byte[] 1MB; (New-Object Random 1).NextBytes($bytes)
$f = [IO.File]::Create("$work\video.mov"); 1..$SizeMB | ForEach-Object { $bytes[0] = $_ % 256; $f.Write($bytes, 0, $bytes.Length) }; $f.Close()

$env:FILER_STATE_DIR = "$work\state"
$app = Start-Process (Resolve-Path 'src\desktop\Filer.Windows\bin\Release\net10.0-windows10.0.26100.0\win-x64\Filer.exe') -PassThru
$A = [System.Windows.Automation.AutomationElement]
function Find($id, $seconds = 15) {
    $condition = New-Object System.Windows.Automation.PropertyCondition($A::AutomationIdProperty, $id)
    $end = (Get-Date).AddSeconds($seconds)
    do { $e = $script:root.FindFirst('Descendants', $condition); if ($e) { return $e }; Start-Sleep -Milliseconds 100 } while ((Get-Date) -lt $end)
    throw "$id did not appear"
}
function Click($id) { (Find $id).GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() }
function Shot($name) { if ($Screenshots) { [Probe]::Shot($app.MainWindowHandle, (Join-Path $Screenshots "$name.png")) } }
function Measure-Phase($name, [scriptblock]$until) {
    $app.Refresh(); $cpu = $app.TotalProcessorTime; $clock = [Diagnostics.Stopwatch]::StartNew(); $private = 0; $set = 0
    [Probe]::Start($app.MainWindowHandle)
    while (-not (& $until $clock.Elapsed.TotalSeconds)) {
        Start-Sleep -Milliseconds 200; $app.Refresh()
        $private = [Math]::Max($private, $app.PrivateMemorySize64); $set = [Math]::Max($set, $app.WorkingSet64)
    }
    $u = [Probe]::Stop(); $app.Refresh(); $s = $clock.Elapsed.TotalSeconds
    [pscustomobject]@{ Phase = $name; Seconds = [Math]::Round($s, 1); PeakPrivateMB = [int]($private / 1MB); PeakWorkingSetMB = [int]($set / 1MB)
        CpuPercentOfPC = [Math]::Round(100 * ($app.TotalProcessorTime - $cpu).TotalSeconds / $s / [Environment]::ProcessorCount, 2)
        UiMedianMs = [Math]::Round($u[0], 2); UiP99Ms = [Math]::Round($u[1], 1); UiMaxMs = [Math]::Round($u[2], 1); Probes = $u[3] }
}
$peer = $null
try {
    # The first handle a starting process reports can be a temporary window, so wait for the real one.
    $end = (Get-Date).AddSeconds(20)
    while ($app.MainWindowTitle -ne 'Filer') {
        Start-Sleep -Milliseconds 200; $app.Refresh()
        if ($app.HasExited) { throw "Filer exited with $($app.ExitCode)" }
        if ((Get-Date) -gt $end) { throw 'The Filer window did not appear' }
    }
    Start-Sleep 1; $app.Refresh()
    $root = $A::FromHandle($app.MainWindowHandle)
    Find ConnectButton | Out-Null; Start-Sleep 3
    $results = @(Measure-Phase 'Idle' { $args[0] -ge 10 })
    Click ConnectButton
    $address = (Find AddressText).Current.Name -split '\s+port\s+'; $code = (Find CodeText).Current.Name
    Start-Sleep 1; Shot 'pairing'
    $results += Measure-Phase 'Showing code' { $args[0] -ge 5 }
    $peer = Start-Process python -PassThru -NoNewWindow -RedirectStandardOutput "$work\peer.txt" -RedirectStandardError "$work\peer.err" `
        -ArgumentList 'tests\interoperability\peer.py', '--typed', $address[0], $address[1], $code, '--send', "$work\video.mov", '--count', $Count
    $null = $peer.Handle
    Find PairRemember | Out-Null; Shot 'approve'; Click PairRemember
    Find TransferAccept | Out-Null; Start-Sleep -Milliseconds 500; Shot 'offer'; Click TransferAccept
    if ($Count -gt 1) { Click ShowFiles }
    $script:shot = $false
    $results += Measure-Phase 'Receiving' { if (-not $script:shot -and $args[0] -gt 1.5) { $script:shot = $true; Shot 'receiving' }; $peer.HasExited -or $args[0] -gt 300 }
    Get-Content "$work\peer.txt", "$work\peer.err"
    Start-Sleep 2
    $results += Measure-Phase 'Afterwards' { $args[0] -ge 10 }
    Shot 'after'
    $results | Format-Table -AutoSize | Out-String -Width 200
    $expected = (Get-FileHash "$work\video.mov").Hash
    $received = @(Get-ChildItem "$work\inbox" -Recurse -File)
    $equal = @($received | Where-Object { (Get-FileHash $_.FullName).Hash -eq $expected }).Count
    "Files with the right hash: $equal of $Count; staging left: $(Test-Path "$work\inbox\.filer-staging")"
    $handle = $app.Handle; $null = $app.CloseMainWindow(); "Closed cleanly: $($app.WaitForExit(10000)), exit code $($app.ExitCode)"
    if ($equal -ne $Count -or $app.ExitCode -ne 0) { throw 'The run did not end cleanly.' }
}
finally {
    if ($peer -and -not $peer.HasExited) { $peer.Kill() }
    if (-not $app.HasExited) { $app.Kill() }
    # A virus scanner can hold a new file for a moment, which must not turn a good run into a failed one.
    foreach ($try in 1..10) { Start-Sleep 1; Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue; if (-not (Test-Path $work)) { break } }
    if (Test-Path $work) { Write-Warning "Could not delete $work" }
}
