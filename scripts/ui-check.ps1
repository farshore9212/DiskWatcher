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
  [DllImport("user32.dll", SetLastError=true)] public static extern bool SystemParametersInfoW(uint a, uint b, IntPtr p, uint f);
  [DllImport("user32.dll", CharSet=CharSet.Ansi)] static extern int EnumDisplaySettingsA(string d, int m, byte[] dm);
  [DllImport("user32.dll", CharSet=CharSet.Ansi)] static extern int ChangeDisplaySettingsA(byte[] dm, int f);
  public static string Res(int w, int h) { for (int i=0;;i++){ var b=new byte[156]; BitConverter.GetBytes((short)156).CopyTo(b,36); if(EnumDisplaySettingsA(null,i,b)==0) return "mode not found";
    if (BitConverter.ToInt32(b,108)==w && BitConverter.ToInt32(b,112)==h) return "change=" + ChangeDisplaySettingsA(b,0); } }
}
"@
Write-Host "resolution: $([U]::Res(1920,1080)) -> $([U]::GetSystemMetrics(0))x$([U]::GetSystemMetrics(1))"
$A = [System.Windows.Automation.AutomationElement]
function Shot([string]$name) {
  $w=1360; $h=900; $ox=280; $oy=70
  $bmp=[System.Drawing.Bitmap]::new($w,$h); $g=[System.Drawing.Graphics]::FromImage($bmp)
  $g.CopyFromScreen($ox,$oy,0,0,[System.Drawing.Size]::new($w,$h))
  $ms=[IO.MemoryStream]::new(); $codec=[System.Drawing.Imaging.ImageCodecInfo]::GetImageEncoders() | Where-Object MimeType -eq "image/jpeg"
  $p=[System.Drawing.Imaging.EncoderParameters]::new(1); $p.Param[0]=[System.Drawing.Imaging.EncoderParameter]::new([System.Drawing.Imaging.Encoder]::Quality,[long]80)
  $bmp.Save($ms,$codec,$p); $b=[Convert]::ToBase64String($ms.ToArray())
  for ($i=0; $i -lt $b.Length; $i+=4000) { Write-Host "IMG|$name|$($b.Substring($i,[Math]::Min(4000,$b.Length-$i)))" }
}
function Windows-Of { $c=[System.Windows.Automation.PropertyCondition]::new($A::ProcessIdProperty,$script:app.Id); $A::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children,$c) }
function Find([string]$text) {
  $walker=[System.Windows.Automation.TreeWalker]::RawViewWalker
  $q=[System.Collections.Generic.Queue[object]]::new(); foreach ($w in (Windows-Of)) { $q.Enqueue($w) }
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

function Keys([string]$k,[int]$ms=700) { [System.Windows.Forms.SendKeys]::SendWait($k); Start-Sleep -Milliseconds $ms }
function Launch { $script:app = Start-Process (Resolve-Path $ExePath).Path -PassThru
  while ($script:app.MainWindowHandle -eq 0) { Start-Sleep -Milliseconds 300; $script:app.Refresh() }
  [void][U]::SetForegroundWindow($script:app.MainWindowHandle); Start-Sleep -Milliseconds 500
  $r=(Windows-Of)[0].Current.BoundingRectangle; Write-Host "window: $r" }
$load = Start-Job { $f=[IO.Path]::GetTempFileName(); $b=[byte[]]::new(24MB); $r=[Random]::new(); for ($i=0;$i -lt 400;$i++) { [IO.File]::WriteAllBytes($f,$b); Start-Sleep -Milliseconds $r.Next(150,700) } }
Add-Type -AssemblyName PresentationFramework
Write-Host "set animation: $([U]::SystemParametersInfoW(0x1043,0,[IntPtr]1,3))"
Launch
function Cpu([string]$n) { $app.Refresh(); $c0=$app.TotalProcessorTime; Start-Sleep -Seconds 10; $app.Refresh(); Write-Host ("CPU {0}: {1:N1}% of one core" -f $n,(($app.TotalProcessorTime-$c0).TotalSeconds*10)) }
try {
  Write-Host "animations enabled: $([System.Windows.SystemParameters]::ClientAreaAnimation) tier $([System.Windows.Media.RenderCapability]::Tier -shr 16)"
  Start-Sleep -Seconds 25; Cpu "expanded"; Click "收起曲线"; Cpu "collapsed"; Click "显示曲线"
  $r=(Find "pwsh.exe").Current.BoundingRectangle; Mouse ($r.X+30) ($r.Y+$r.Height/2) "left"; Start-Sleep -Milliseconds 700; Shot "20-selected"
  Click "活动日志"; Start-Sleep -Milliseconds 700; Shot "21-log"
  Click "更多"; Click "清空统计"; Start-Sleep -Milliseconds 300; Shot "22-toast"; Start-Sleep -Seconds 4; Shot "23-toast-gone"
  Click "应用与服务"; Start-Sleep -Milliseconds 700; Shot "24-back"
  Click "更多"; Click "运行诊断"; Start-Sleep -Seconds 1; Shot "25-diagnostics"
} catch { Write-Host "ERROR: $_ $($_.ScriptStackTrace)"; Shot "99-error" } finally { if (-not $app.HasExited) { $app.Kill() }; Stop-Job $load; Remove-Job $load -Force }
exit 0
