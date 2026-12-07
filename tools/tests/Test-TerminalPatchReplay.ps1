[CmdletBinding()]
param([string]$NativeSourceRoot)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path "$PSScriptRoot/../..").Path
$inputs = "$repo/tools/native-terminal-app"
$lock = Get-Content "$inputs/source.lock.json" -Raw | ConvertFrom-Json
$source = if ($NativeSourceRoot) { [IO.Path]::GetFullPath($NativeSourceRoot) } else { "$repo/artifacts/wt790" }
$fixture = Join-Path $repo ('artifacts/task3-patch-replay/' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixture -Force | Out-Null
$paths = @($lock.patches.outputs.path | Sort-Object -Unique)
foreach ($path in $paths) {
    $start = [Diagnostics.ProcessStartInfo]::new('git')
    $start.WorkingDirectory = $source
    $start.UseShellExecute = $false; $start.CreateNoWindow = $true; $start.RedirectStandardOutput = $true; $start.RedirectStandardError = $true
    $start.ArgumentList.Add('show'); $start.ArgumentList.Add("$($lock.upstreamCommit):$path")
    $process = [Diagnostics.Process]::Start($start)
    $original = $process.StandardOutput.ReadToEnd(); $errorText = $process.StandardError.ReadToEnd(); $process.WaitForExit()
    if ($process.ExitCode -ne 0) { throw "Pinned source read failed: $errorText" }
    $process.Dispose()
    New-Item -ItemType Directory -Path (Split-Path "$fixture/$path" -Parent) -Force | Out-Null
    [IO.File]::WriteAllText("$fixture/$path", $original, [Text.UTF8Encoding]::new($false))
}
git -C $fixture init --quiet
if ($LASTEXITCODE -ne 0) { throw 'Fixture git initialization failed' }
foreach ($patch in $lock.patches) {
    # These inputs are locked as LF text; Windows checkouts can contain CRLF.
    # Feed git the same normalized bytes that the source lock authenticates.
    $patchText = [IO.File]::ReadAllText("$inputs/$($patch.input)").Replace("`r`n", "`n")
    $patchHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($patchText)))
    if ($patchHash -cne $patch.sha256Lf) { throw "Patch input differs: $($patch.input)" }
    $replayPatch = Join-Path $fixture $patch.input
    [IO.File]::WriteAllText($replayPatch, $patchText, [Text.UTF8Encoding]::new($false))
    git -C $fixture apply --ignore-space-change --check $replayPatch
    if ($LASTEXITCODE -ne 0) { throw "Patch preimage rejected: $($patch.input)" }
    git -C $fixture apply --ignore-space-change $replayPatch
    if ($LASTEXITCODE -ne 0) { throw "Patch application failed: $($patch.input)" }
    foreach ($output in $patch.outputs) {
        $actual = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes([IO.File]::ReadAllText("$fixture/$($output.path)").Replace("`r`n","`n"))))
        if ($actual -cne $output.sha256Lf) { throw "Incorrect ordered postimage: $($output.path)" }
    }
    "PASS: clean replay $($patch.input), every exact postimage"
}
"Evidence: $fixture"
