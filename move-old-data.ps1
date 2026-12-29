# The product used to be called Dark Factory. Its data (tickets, keys, hidden tests) moves with the name, once. Called by start.ps1 and setup.ps1.
function MoveOldData($To) {
    $from = Join-Path $HOME '.dark-factory'
    if ($env:FORWARD_FACTORY_HOME -or (Test-Path $To) -or -not (Test-Path $from)) { return }
    # A rename: everything moves, or nothing does.
    try { Rename-Item -LiteralPath $from -NewName (Split-Path $To -Leaf) -ErrorAction Stop }
    catch { throw "The data of the previous version is in use. Close its black window and VS Code, then try again. $($_.Exception.Message)" }
    # The old program goes; the folder stays, it says that the `factory` command was installed.
    foreach ($d in 'bin', 'build') { $p = Join-Path $To $d; if (Test-Path $p) { Get-ChildItem $p -Force | Remove-Item -Recurse -Force } }
    # Git records where each worktree is.
    $wt = Join-Path $To 'wt'
    if ((Test-Path $wt) -and (Get-Command git -ErrorAction SilentlyContinue)) {
        $ErrorActionPreference = 'Continue'
        Get-ChildItem $wt -Directory | ForEach-Object { git -C $_.FullName worktree repair 2>&1 | Out-Null }
    }
    Write-Host "Your data moved from $from to $To."
}
