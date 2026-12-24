# Mutation checks: break one safety rule at a time in a temp copy of core/, run the whole
# suite against it, and expect it to FAIL. A mutation that still passes means no test
# guards that rule. Each target string must exist exactly, so a mutation cannot rot silently.
# Usage: powershell -NoProfile -ExecutionPolicy Bypass -File nt8/copier/mutate.ps1
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$mutations = @(
  @{ Name = '1 chaining allowed (IsCopierName always false)'; File = 'OrderMap.cs'
     From = 'return orderName != null && orderName.StartsWith(Prefix, StringComparison.Ordinal);'; To = 'return false;' },
  @{ Name = '2 no dedupe (Seen check removed)'; File = 'Planner.cs'
     From = 'if (map.Seen(g.Id, leaderOrder.Id, m.Account) || !followerActive(m.Account)) continue;'; To = 'if (!followerActive(m.Account)) continue;' },
  @{ Name = '3 over max qty not refused'; File = 'Planner.cs'
     From = 'if (opening > m.MaxQty || resulting > m.MaxQty)'; To = 'if (false)' },
  @{ Name = '4 exit not capped by copied position'; File = 'Planner.cs'
     From = 'return Math.Min(leaderQty * multiplier, Math.Abs(copiedPosition));'; To = 'return leaderQty * multiplier;' },
  @{ Name = '5 starts armed (config arms everyone)'; File = 'Engine.cs'
     From = 'Note("config-applied", null, cfg.Groups.Count + " groups");'
     To = 'foreach (var gg in cfg.Groups) foreach (var mm in gg.Followers) armed.Add(AK(gg.Id, mm.Account)); Note("config-applied", null, cfg.Groups.Count + " groups");' },
  @{ Name = '6 flatten expiry 15 s -> 60 s'; File = 'Model.cs'
     From = 'public const long FlattenCommandExpiryMs = 15000;'; To = 'public const long FlattenCommandExpiryMs = 60000;' },
  @{ Name = '7 Flatten all ignores skip list'; File = 'Commands.cs'
     From = 'GroupAccounts().Where(a => !Config.SkipFlattenAll.Contains(a))'; To = 'GroupAccounts().Where(a => true)' },
  @{ Name = '8 left-open grace removed'; File = 'Reconciler.cs'
     From = 'now - pc.At >= CopierTimings.LeftOpenGraceMs'; To = 'true' },
  @{ Name = '9 alerts repeated (no dedupe by key)'; File = 'Engine.cs'
     From = 'if (!alertKeys.Add(key)) return;'; To = 'alertKeys.Add(key);' },
  @{ Name = '10 removing a follower cancels its orders'; File = 'Engine.cs'
     From = 'CopyPlanner.Member(g, parts[1]) == null) { armed.Remove(k); pendingJoin.Remove(k); }'
     To = 'CopyPlanner.Member(g, parts[1]) == null) { armed.Remove(k); pendingJoin.Remove(k); foreach (var oo in workingOrders.Values.Where(x => Acct.Same(x.Account, parts[1])).ToList()) broker.Cancel(oo.Id); }' },
  @{ Name = '11 corrupt map reads as empty'; File = 'OrderMap.cs'
     From = 'if (lines[0] != Header) throw new FormatException("copier state has no TCMAP1 header");'; To = 'if (lines[0] != Header) return new OrderMap();' },
  @{ Name = '12 shadow mode sends orders'; File = 'Engine.cs'
     From = 'Note("shadow", a.Follower, a.ToString());'; To = 'Note("shadow", a.Follower, a.ToString()); if (a.Kind == ActionKind.Submit) broker.Submit(a.Request);' },
  @{ Name = '13 replayed history copied (finished orders planned)'; File = 'Planner.cs'
     From = 'if (!leaderOrder.IsWorking) return plan;'; To = 'if (previous != null && !leaderOrder.IsWorking) return plan;' },
  @{ Name = '14 follower exits not trimmed after fills'; File = 'Reconciler.cs'
     From = 'TrimExits(g, e.Account, e.Instrument);'; To = '' },
  @{ Name = '15 working entries ignored by max qty'; File = 'Engine.cs'
     From = '(f, i, oco) => PendingOpening(g, f, i, oco)'; To = 'null' }
)

$survived = 0
foreach ($m in $mutations) {
  $tmp = Join-Path $env:TEMP ("copier-mut-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
  New-Item -ItemType Directory -Path $tmp | Out-Null
  try {
    Copy-Item (Join-Path $root 'core\*.cs') $tmp
    $path = Join-Path $tmp $m.File
    $text = [IO.File]::ReadAllText($path)
    $count = ([regex]::Matches($text, [regex]::Escape($m.From))).Count
    if ($count -ne 1) { Write-Host "BROKEN   $($m.Name): target found $count times in $($m.File) (expected 1)"; exit 2 }
    [IO.File]::WriteAllText($path, $text.Replace($m.From, $m.To))
    $out = & (Join-Path $root 'run-tests.ps1') -Core $tmp *>&1 | Out-String
    $code = $LASTEXITCODE
    # A mutant that does not compile proves nothing about the tests.
    if ($out -match 'BUILD FAILED') { Write-Host "BROKEN   $($m.Name): mutant does not compile"; exit 2 }
    if ($code -ne 0) {
      $first = ($out -split "`r?`n" | Where-Object { $_ -like 'FAIL *' } | Select-Object -First 1)
      Write-Host "KILLED   $($m.Name)   <- $first"
    }
    else { Write-Host "SURVIVED $($m.Name)"; $survived++ }
  } finally { Remove-Item -Recurse -Force -ErrorAction SilentlyContinue $tmp }
}
Write-Host "$($mutations.Count - $survived)/$($mutations.Count) killed"
if ($survived -gt 0) { exit 1 }
exit 0
