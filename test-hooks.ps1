<#
  Self-check for the settings.json surgery, which is the only part of this repo
  that can quietly eat someone else's config.

      powershell -ExecutionPolicy Bypass -File test-hooks.ps1
#>
#Requires -Version 5.1
$ErrorActionPreference = 'Stop'
. (Join-Path (Split-Path -Parent $MyInvocation.MyCommand.Path) 'hooks-lib.ps1')

$flag = 'C:\Users\test\AppData\Local\claude-glow\glow'
$fails = 0

function Assert {
    param([string] $Name, [bool] $Condition)
    if ($Condition) {
        Write-Host "  ok   $Name"
    } else {
        Write-Host "  FAIL $Name" -ForegroundColor Red
        $script:fails++
    }
}

# Round-trip through JSON the way install.ps1 does, so the test exercises the
# real ConvertTo-Json / ConvertFrom-Json shapes rather than in-memory hashtables.
function Roundtrip {
    param($Settings)
    return ConvertTo-GlowHashtable (($Settings | ConvertTo-Json -Depth 32) | ConvertFrom-Json)
}

function Count-GlowHook {
    param($Settings)
    $n = 0
    if ($Settings.Contains('hooks')) {
        foreach ($event in $Settings['hooks'].Keys) {
            foreach ($group in @($Settings['hooks'][$event])) {
                foreach ($h in @($group['hooks'])) { if (Test-GlowHook $h) { $n++ } }
            }
        }
    }
    return $n
}

$wiringCount = (Get-GlowWiring -FlagPath $flag).Count

Write-Host 'empty settings'
$s = Roundtrip (Merge-GlowHook -Settings ([ordered] @{}) -FlagPath $flag)
Assert 'adds one hook per wiring entry' ((Count-GlowHook $s) -eq $wiringCount)
Assert 'Stop group has no matcher'      (-not @($s.hooks.Stop)[0].Contains('matcher'))
Assert 'PreToolUse matcher is set'      (@($s.hooks.PreToolUse)[0]['matcher'] -eq 'AskUserQuestion')
Assert 'exec form, not shell form'      ($null -ne @(@($s.hooks.Stop)[0]['hooks'])[0]['args'])

Write-Host 'idempotent'
$twice = Roundtrip (Merge-GlowHook -Settings $s -FlagPath $flag)
Assert 're-running adds nothing' ((Count-GlowHook $twice) -eq $wiringCount)

Write-Host 'preserves unrelated config'
$existing = ConvertTo-GlowHashtable (@'
{
  "model": "opus",
  "hooks": {
    "PostToolUse": [
      { "matcher": "Edit", "hooks": [ { "type": "command", "command": "prettier --write" } ] }
    ],
    "Stop": [
      { "hooks": [ { "type": "command", "command": "say done" } ] }
    ]
  }
}
'@ | ConvertFrom-Json)

$merged = Roundtrip (Merge-GlowHook -Settings $existing -FlagPath $flag)
Assert 'top-level keys survive'      ($merged['model'] -eq 'opus')
Assert 'foreign matcher group kept'  (@($merged.hooks.PostToolUse | Where-Object { $_['matcher'] -eq 'Edit' }).Count -eq 1)
Assert 'foreign hook not displaced'  (@(@($merged.hooks.Stop)[0]['hooks'] | Where-Object { $_['command'] -eq 'say done' }).Count -eq 1)
Assert 'joined the matcherless Stop group, did not fork one' (@($merged.hooks.Stop).Count -eq 1)
Assert 'glow hooks all present'      ((Count-GlowHook $merged) -eq $wiringCount)

Write-Host 'uninstall'
$clean = Roundtrip (Remove-GlowHook -Settings $merged)
Assert 'no glow hooks left'         ((Count-GlowHook $clean) -eq 0)
Assert 'foreign hooks still there'  (@(@($clean.hooks.Stop)[0]['hooks'] | Where-Object { $_['command'] -eq 'say done' }).Count -eq 1)
Assert 'prettier still there'       (@($clean.hooks.PostToolUse).Count -eq 1)
Assert 'emptied events dropped'     (-not $clean.hooks.Contains('UserPromptSubmit'))
Assert 'top-level keys survive'     ($clean['model'] -eq 'opus')

Write-Host 'wsl wiring'
$wslFlag = '/mnt/c/Users/test user/AppData/Local/claude-glow/glow'
$w = Roundtrip (Merge-GlowHook -Settings ([ordered] @{}) -FlagPath $wslFlag `
        -Platform Wsl -TouchExe '/bin/touch' -RmExe '/bin/rm')
$wslOn  = @(@($w.hooks.Stop)[0]['hooks'])[0]
$wslOff = @(@($w.hooks.SessionEnd)[0]['hooks'])[0]
Assert 'glow-on uses touch'            ($wslOn['command'] -eq '/bin/touch')
Assert 'glow-off uses rm -f'           ($wslOff['command'] -eq '/bin/rm' -and @($wslOff['args'])[0] -eq '-f')
Assert 'path passed as an argv entry, so the space needs no quoting' (
    @($wslOn['args'])[0] -eq $wslFlag)
Assert 'recognised as ours'            ((Count-GlowHook $w) -eq $wiringCount)
Assert 'uninstall strips wsl entries'  ((Count-GlowHook (Roundtrip (Remove-GlowHook -Settings $w))) -eq 0)

Write-Host 'settings file encoding'
$tmp = Join-Path $env:TEMP "claude-glow-bom-$PID.json"
Write-GlowSettings -Settings (Merge-GlowHook -Settings ([ordered] @{ model = 'opus' }) -FlagPath $flag) -Path $tmp
$bytes = [System.IO.File]::ReadAllBytes($tmp)
# A leading BOM makes Node's JSON.parse throw, and this file is read by Node.
Assert 'no UTF-8 BOM' (-not ($bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF))
Assert 'round-trips as valid JSON' (
    ((Get-Content -LiteralPath $tmp -Raw | ConvertFrom-Json).model) -eq 'opus')
Remove-Item $tmp -Force -ErrorAction SilentlyContinue

Write-Host 'uninstall from a file we never touched'
$virgin = ConvertTo-GlowHashtable ('{"model":"opus"}' | ConvertFrom-Json)
$after  = Remove-GlowHook -Settings $virgin
Assert 'no-op' ($after['model'] -eq 'opus' -and -not $after.Contains('hooks'))

Write-Host ''
if ($fails -eq 0) { Write-Host 'all checks passed' -ForegroundColor Green; exit 0 }
Write-Host "$fails check(s) failed" -ForegroundColor Red
exit 1
