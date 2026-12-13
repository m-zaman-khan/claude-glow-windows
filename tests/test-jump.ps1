#Requires -Version 5.1
<#
  test-jump.ps1 - finding and raising a session's window.

  Opens a console and a window of its own, describes each as a Claude Code
  session, and checks GlowJump finds the right window: the console path for a
  CLI session, the parent walk for everything else. Never touches real
  sessions, the real install or Claude Code's own files. Needs a desktop.
#>
$ErrorActionPreference = 'Stop'
$here = Join-Path (Split-Path -Parent $PSScriptRoot) 'src'
Add-Type -Path (Join-Path $here 'GlowShared.cs'), (Join-Path $here 'GlowJump.cs') -ReferencedAssemblies System.Drawing
Add-Type @'
using System; using System.Text; using System.Runtime.InteropServices;
public static class JumpProbe {
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    public static string Title(IntPtr h) { StringBuilder s = new StringBuilder(512); GetWindowText(h, s, 512); return s.ToString(); }
}
'@

$script:fail = 0
function Check([string] $name, [bool] $ok) {
    if ($ok) { Write-Host "  ok    $name" } else { Write-Host "  FAIL  $name" -ForegroundColor Red; $script:fail++ }
}
function New-Info([string] $id, [int] $procId, [string] $entry, [string] $cwd) {
    $i = New-Object ClaudeSessionInfo
    $i.SessionId = $id; $i.Pid = $procId; $i.Entrypoint = $entry; $i.Cwd = $cwd; $i.Name = ''
    return $i
}

$tag = 'glow-jump-' + [Guid]::NewGuid().ToString('N').Substring(0, 8)
$started = @()
try {
    Write-Host 'links'
    Check 'Cursor gets the cursor:// open-session link' ([GlowJump]::EditorUri('Cursor', 'abc') -eq 'cursor://anthropic.claude-code/open?session=abc')
    Check 'VS Code gets vscode://'                      ([GlowJump]::EditorUri('Code', 'abc') -eq 'vscode://anthropic.claude-code/open?session=abc')
    Check 'an unknown editor gets no link'             ($null -eq [GlowJump]::EditorUri('notepad', 'abc'))

    Write-Host 'unknown and dead sessions'
    $index = New-Object 'System.Collections.Generic.Dictionary[string,ClaudeSessionInfo]'
    $reason = $null
    Check 'an id with no session file cannot be found' ($null -eq [GlowJump]::Find('nope', $index, [ref] $reason) -and $reason -match 'no running')
    $gone = Start-Process ping.exe -ArgumentList '-n', '1', '127.0.0.1' -WindowStyle Hidden -PassThru
    $gone.WaitForExit()
    $index['dead'] = New-Info 'dead' $gone.Id 'cli' $here
    Check 'a session whose process ended is refused'   ($null -eq [GlowJump]::Find('dead', $index, [ref] $reason) -and $reason -match 'ended')

    Write-Host 'a CLI session in a console'
    # Through the real exe: a console process (this test) cannot attach to a
    # second console, while Glow.exe - like the overlay and the window - has none.
    . (Join-Path (Split-Path -Parent $PSScriptRoot) 'scripts\hooks-lib.ps1')
    $exe = Build-GlowExe -SourcePath (Join-Path $here 'Glow.cs') -OutputPath (Join-Path $env:TEMP "$tag.exe")
    $prof = Join-Path $env:TEMP "$tag-profile"
    New-Item -ItemType Directory -Path (Join-Path $prof '.claude\sessions') -Force | Out-Null
    # Whatever the default terminal is - the classic console or Windows Terminal.
    $cmd = Start-Process cmd.exe -ArgumentList '/k', "title $tag-console" -PassThru
    $started += $cmd
    Start-Sleep -Seconds 2
    $ft = (Get-Process -Id $cmd.Id).StartTime.ToFileTimeUtc()
    $json = '{"pid":' + $cmd.Id + ',"sessionId":"jump-cli","procStart":"' + $ft + '","pidDomain":"win32:x","entrypoint":"cli","cwd":"C:\\work"}'
    [IO.File]::WriteAllText((Join-Path $prof ".claude\sessions\$($cmd.Id).json"), $json)
    $psi = New-Object Diagnostics.ProcessStartInfo $exe, '--jump jump-cli'
    $psi.UseShellExecute = $false
    $psi.EnvironmentVariables['USERPROFILE'] = $prof
    $psi.EnvironmentVariables.Remove('CLAUDE_CONFIG_DIR')
    $j = [Diagnostics.Process]::Start($psi); $j.WaitForExit(15000) | Out-Null
    Start-Sleep -Milliseconds 600
    $fg = [JumpProbe]::Title([JumpProbe]::GetForegroundWindow())
    Check 'Glow.exe --jump succeeds for a CLI session'  ($j.ExitCode -eq 0)
    Check 'and brings that console to the front'       ($fg -like "*$tag-console*")
    Write-Host "        (foreground now: '$fg')"
    $psi.Arguments = '--jump no-such-session'
    $j = [Diagnostics.Process]::Start($psi); $j.WaitForExit(15000) | Out-Null
    Check 'and fails cleanly for an unknown session'   ($j.ExitCode -eq 1)

    Write-Host 'anything else: the parent walk'
    # A window-owning process with a windowless child, standing in for an editor
    # and the claude process it hosts.
    $pidFile = Join-Path $env:TEMP "$tag.pid"
    $form = @"
Add-Type -AssemblyName System.Windows.Forms
`$f = New-Object Windows.Forms.Form; `$f.Text = '$tag-editor'; `$f.Width = 420; `$f.Height = 160
`$c = Start-Process ping.exe -ArgumentList '-n','90','127.0.0.1' -WindowStyle Hidden -PassThru
Set-Content -LiteralPath '$pidFile' -Value `$c.Id
[Windows.Forms.Application]::Run(`$f)
"@
    $host2 = Start-Process powershell.exe -ArgumentList '-NoProfile', '-Command', $form -PassThru -WindowStyle Minimized
    $started += $host2
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while (-not (Test-Path $pidFile) -and $sw.Elapsed.TotalSeconds -lt 15) { Start-Sleep -Milliseconds 200 }
    $childPid = [int] (Get-Content $pidFile -Raw).Trim()
    $started += Get-Process -Id $childPid -ErrorAction SilentlyContinue
    $e = $null
    $sw = [Diagnostics.Stopwatch]::StartNew()
    do {
        Start-Sleep -Milliseconds 300
        $e = [GlowJump]::Find((New-Info 'ed' $childPid 'claude-vscode' "C:\work\$tag-editor"), [ref] $reason)
    } while (($null -eq $e -or [JumpProbe]::Title($e.Window) -ne "$tag-editor") -and $sw.Elapsed.TotalSeconds -lt 15)
    Check 'walks up from a windowless process to its parent''s window' ($null -ne $e -and [JumpProbe]::Title($e.Window) -eq "$tag-editor")
    Check 'and says how'                                ($null -ne $e -and $e.How -eq 'parent powershell')
    Check 'no link for an editor it does not know'      ($null -ne $e -and $null -eq $e.Uri)

    Write-Host 'raise'
    if ($e) {
        [GlowJump]::Raise($e.Window)
        Start-Sleep -Milliseconds 500
        Check 'brings the window to the front'          ([JumpProbe]::GetForegroundWindow() -eq $e.Window)
    }
} finally {
    foreach ($p in $started) { if ($p -and -not $p.HasExited) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue } }
    Remove-Item (Join-Path $env:TEMP "$tag.pid") -Force -ErrorAction SilentlyContinue
    Remove-Item (Join-Path $env:TEMP "$tag-profile"), (Join-Path $env:TEMP "$tag.exe") -Recurse -Force -ErrorAction SilentlyContinue
}

if ($script:fail) { Write-Host "FAIL: $($script:fail) check(s)" -ForegroundColor Red; exit 1 }
Write-Host 'PASS'
exit 0
