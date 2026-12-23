param([string]$ExePath = "dist/win-x64/DiskWatcher.exe")
$ErrorActionPreference = "Stop"
Add-Type -AssemblyName System.Windows.Forms, System.Drawing, UIAutomationClient, UIAutomationTypes
Add-Type -TypeDefinition @"
using System; using System.Runtime.InteropServices;
public static class U {
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, int x, int y, uint d, UIntPtr e);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int c);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern int GetSystemMetrics(int i);
  [DllImport("user32.dll", CharSet=CharSet.Ansi)] static extern int EnumDisplaySettingsA(string d, int m, byte[] dm);
  [DllImport("user32.dll", CharSet=CharSet.Ansi)] static extern int ChangeDisplaySettingsA(byte[] dm, int f);
  public static string Res(int w, int h) { for (int i=0;;i++){ var b=new byte[156]; BitConverter.GetBytes((short)156).CopyTo(b,36); if(EnumDisplaySettingsA(null,i,b)==0) return "mode not found";
    if (BitConverter.ToInt32(b,108)==w && BitConverter.ToInt32(b,112)==h) return "change=" + ChangeDisplaySettingsA(b,0); } }
}
"@
Write-Host "resolution: $([U]::Res(1920,1080)) -> $([U]::GetSystemMetrics(0))x$([U]::GetSystemMetrics(1))"
$A = [System.Windows.Automation.AutomationElement]
function Shot([string]$name) {
  $w=[U]::GetSystemMetrics(0); $h=[U]::GetSystemMetrics(1)
  $bmp=[System.Drawing.Bitmap]::new($w,$h); $g=[System.Drawing.Graphics]::FromImage($bmp)
  $g.CopyFromScreen(0,0,0,0,[System.Drawing.Size]::new($w,$h))
  $ms=[IO.MemoryStream]::new(); $codec=[System.Drawing.Imaging.ImageCodecInfo]::GetImageEncoders() | Where-Object MimeType -eq "image/jpeg"
  $p=[System.Drawing.Imaging.EncoderParameters]::new(1); $p.Param[0]=[System.Drawing.Imaging.EncoderParameter]::new([System.Drawing.Imaging.Encoder]::Quality,[long]72)
  $bmp.Save($ms,$codec,$p); $b=[Convert]::ToBase64String($ms.ToArray())
  for ($i=0; $i -lt $b.Length; $i+=4000) { Write-Host "IMG|$name|$($b.Substring($i,[Math]::Min(4000,$b.Length-$i)))" }
}
function Find([string]$text) {
  $walker=[System.Windows.Automation.TreeWalker]::RawViewWalker
  $q=[System.Collections.Generic.Queue[object]]::new(); $q.Enqueue($A::FromHandle($script:app.MainWindowHandle))
  while ($q.Count) { $e=$q.Dequeue(); if ($e.Current.Name -like $text -and -not $e.Current.IsOffscreen -and $e.Current.BoundingRectangle.Width -gt 0) { return $e }
    $c=$walker.GetFirstChild($e); while ($c) { $q.Enqueue($c); $c=$walker.GetNextSibling($c) } }
  Write-Host "NOT FOUND: $text"; return $null
}
function Mouse([double]$x,[double]$y,[string]$button) {
  [void][U]::SetCursorPos([int]$x-3,[int]$y); Start-Sleep -Milliseconds 80; [void][U]::SetCursorPos([int]$x,[int]$y); Start-Sleep -Milliseconds 150
  if ($button -eq "left") { [U]::mouse_event(2,0,0,0,[UIntPtr]::Zero); [U]::mouse_event(4,0,0,0,[UIntPtr]::Zero) }
  if ($button -eq "right") { [U]::mouse_event(8,0,0,0,[UIntPtr]::Zero); [U]::mouse_event(16,0,0,0,[UIntPtr]::Zero) }
}
function Click([string]$text,[string]$button="left") { $e=Find $text; if ($e) { $r=$e.Current.BoundingRectangle; Mouse ($r.X+$r.Width/2) ($r.Y+$r.Height/2) $button; Start-Sleep -Milliseconds 400 } }

$load = Start-Job { $f=[IO.Path]::GetTempFileName(); $b=[byte[]]::new(24MB); $r=[Random]::new(); for ($i=0;$i -lt 150;$i++) { [IO.File]::WriteAllBytes($f,$b); Start-Sleep -Milliseconds $r.Next(150,700) } }
$app = Start-Process (Resolve-Path $ExePath).Path -PassThru
try {
  while ($app.MainWindowHandle -eq 0) { Start-Sleep -Milliseconds 300; $app.Refresh() }
  [void][U]::ShowWindow($app.MainWindowHandle,3); [void][U]::SetForegroundWindow($app.MainWindowHandle)
  Start-Sleep -Seconds 12
  Click "暂停监控"; Start-Sleep -Seconds 1; Shot "1-paused"
  Start-Sleep -Seconds 6
  Click "开始监控"; Start-Sleep -Seconds 9
  $old = Start-Process (Resolve-Path $ExePath).Path -PassThru; $old.WaitForExit()
  Mouse 1760 250 ""; Start-Sleep -Milliseconds 700; Shot "6-hover-blank-above-line"
  Mouse 1560 250 ""; Start-Sleep -Milliseconds 700; Shot "7-hover-in-gap"
  Mouse 1330 340 ""; Start-Sleep -Milliseconds 700; Shot "8-hover-old-segment"
} finally { if (-not $app.HasExited) { $app.Kill() }; Stop-Job $load; Remove-Job $load -Force }
exit 0
