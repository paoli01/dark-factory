<#
.SYNOPSIS
  Prepares a Windows machine for Forward Factory: tools, agent CLI, OpenSpec, BMAD, then the target repo.
  The interface calls this same script from the Installation page.
.EXAMPLE
  .\setup.ps1 -CheckOnly                      # diagnostics, changes nothing
  .\setup.ps1 -RepoPath C:\src\MyApp          # equips an existing repo
  .\setup.ps1 -Engine claude            # copilot, claude, codex or gemini
  .\setup.ps1 -Engine ide               # Copilot in VS Code or Visual Studio, without any CLI
  .\setup.ps1 -RepoPath C:\src\New -New -Template python   # creates an empty project, ready for the factory
  .\setup.ps1 -RepoPath C:\src\App -Build 'make' -Test 'make test'   # any other language
  .\setup.ps1 -InstallMissing           # also installs git, Node, .NET... through winget
  .\setup.ps1 -Proxy http://proxy:8080 -NoProxy .internal.example.com   # behind a proxy, -Proxy none to remove it
#>
[CmdletBinding()]
param(
    [string]$RepoPath,
    # auto: the previous choice, otherwise the first CLI found, otherwise the one whose API key is in the environment, otherwise Copilot.
    [ValidateSet('auto', 'copilot', 'claude', 'codex', 'gemini', 'ide')][string]$Engine = 'auto',
    [switch]$New,
    # Type of the new software.
    [ValidateSet('classlib', 'console', 'web', 'blazor', 'node', 'python', 'java', 'go', 'rust', 'other')][string]$Template = 'classlib',
    # .NET only: net8.0, net10.0... By default, the most recent of the installed SDKs.
    [string]$Framework,
    # Build and test commands, for any language the script does not recognize by itself.
    [string]$Build,
    [string]$Test,
    # Commits the setup in an existing repo, on the current branch. Nothing is pushed.
    [switch]$Commit,
    # The tools are already there: only prepare the repo. The interface uses it for every ticket.
    [switch]$RepoOnly,
    [switch]$CheckOnly,
    [switch]$InstallMissing,
    # Outputs besides the code: an executable for this machine's system (.exe on Windows), a Dockerfile, a GitHub Actions CI that replays the sensors.
    [switch]$Exe,
    [switch]$Docker,
    [switch]$Ci,
    [switch]$SkipBmad,
    [switch]$SkipEgm,
    # http://host:port, set in the user's environment variables. 'none' removes them.
    [string]$Proxy,
    # Addresses to reach without a proxy, separated by commas: internal npm registry, GitHub Enterprise...
    [string]$NoProxy,
    [Alias('SkipCopilotTest')][switch]$SkipAgentTest
)
$ErrorActionPreference = 'Stop'
if ($RepoOnly) { $InstallMissing = $false; $SkipAgentTest = $true }
$env:OPENSPEC_TELEMETRY = '0'
$env:NO_COLOR = '1'
# Started by the interface, which reads UTF-8.
if ([Console]::IsOutputRedirected) { try { [Console]::OutputEncoding = New-Object Text.UTF8Encoding $false } catch { } }

# Versions the whole was tested with. To be raised here, in a single place.
$OpenSpecVersion = '2.4.2'
# Needs: an option the factory needs, missing from old versions.
$Engines = [ordered]@{
    copilot = @{ Label = 'Copilot CLI'; Package = '@github/copilot'; Version = '1.0.129'; Winget = 'GitHub.Copilot'; Key = $null
        Help = @('help'); Needs = '--usage-output-file'; Login = 'copilot login'
        Test = @('-p', 'Reply with the single word OK.', '-s', '--no-ask-user', '--no-color', '--max-ai-credits', '30')
        Hint = 'the policy "Copilot CLI" is disabled by your organization: ask the GitHub admin' }
    claude  = @{ Label = 'Claude Code'; Package = '@anthropic-ai/claude-code'; Version = '2.1.358'; Winget = 'Anthropic.ClaudeCode'; Key = 'ANTHROPIC_API_KEY'
        Help = @('--help'); Needs = '--max-budget-usd'; Login = 'claude auth login'
        Test = @('-p', 'Reply with the single word OK.', '--no-session-persistence', '--max-budget-usd', '0.50', '--tools', 'Read')
        Hint = 'key refused or account without credit: check on platform.claude.com' }
    codex   = @{ Label = 'Codex CLI'; Package = '@openai/codex'; Version = '0.180.0'; Winget = $null; Key = 'CODEX_API_KEY'
        Help = @('exec', '--help'); Needs = '--output-last-message'; Login = 'codex login'
        Test = @('exec', 'Reply with the single word OK.', '--ephemeral', '--skip-git-repo-check', '--sandbox', 'read-only', '--color', 'never')
        Hint = 'key refused or account without credit: check on platform.openai.com' }
    gemini  = @{ Label = 'Gemini CLI'; Package = '@google/gemini-cli'; Version = '0.74.1'; Winget = $null; Key = 'GEMINI_API_KEY'
        Help = @('--help'); Needs = '--policy'; Login = 'gemini'
        Test = @('-p', 'Reply with the single word OK.', '--skip-trust', '--output-format', 'text')
        Hint = 'key refused or quota exhausted: check on aistudio.google.com' }
}

$FactoryHome = if ($env:FORWARD_FACTORY_HOME) { $env:FORWARD_FACTORY_HOME } else { Join-Path $HOME '.forward-factory' }

function Step($t) { Write-Host "`n$t" -ForegroundColor Yellow }
function Ok($t)   { Write-Host "  OK  $t" -ForegroundColor Green }
function Warn($t) { Write-Host "  !   $t" -ForegroundColor DarkYellow }
function Fail($t) { Write-Host "  KO  $t" -ForegroundColor Red }
function Has($c)  { [bool](Get-Command $c -ErrorAction SilentlyContinue) }
# The VS Code extension puts in its terminal's PATH a "copilot" launcher that only offers to install the CLI.
# It does not count as an installation, and it would wait for a keyboard answer.
function FindCli($Name) {
    Get-Command $Name -All -CommandType Application -ErrorAction SilentlyContinue |
        Where-Object { $_.Source -notmatch 'globalStorage' } | Select-Object -First 1 -ExpandProperty Source
}
function Native([string]$What, [scriptblock]$Cmd) {
    & $Cmd
    if ($LASTEXITCODE -ne 0) { throw "$What failed (code $LASTEXITCODE)." }
}
function WriteUtf8($Path, $Text) { [IO.File]::WriteAllText($Path, $Text, (New-Object Text.UTF8Encoding $false)) }
# At the end of the list: the slowest go last.
function AddSensor($Name, $Command, $Requires) {
    $file = Join-Path $RepoPath 'factory.json'
    $json = [IO.File]::ReadAllText($file)
    $end = [regex]::Match($json, '"sensors"\s*:\s*\[[\s\S]*?\}(?=\s*\])')
    if (-not $end.Success) { throw 'factory.json: the list of sensors was not found.' }
    $extra = if ($Requires) { ", `"requires`": `"$Requires`"" } else { '' }
    WriteUtf8 $file $json.Insert($end.Index + $end.Length, ",`n    { `"name`": `"$Name`", `"command`": $(ConvertTo-Json $Command -Compress)$extra }")
}
# The deliverable program of this repo. Called before writing to it: an impossible request must leave nothing behind.
function ExeCommand {
    $tracked = @(git ls-files --cached --others --exclude-standard)
    # The project that starts, not a library nor the tests.
    $app = $tracked | Where-Object { $_ -match '\.csproj$' } | Where-Object { $t = [IO.File]::ReadAllText((Join-Path $RepoPath $_)); $t -notmatch 'Microsoft\.NET\.Test\.Sdk' -and $t -match 'Microsoft\.NET\.Sdk\.Web|<OutputType>(Win)?Exe' } | Select-Object -First 1
    $package = if ($app) { "dotnet publish `"$app`" -c Release --use-current-runtime --self-contained -p:PublishSingleFile=true -o dist" }
        elseif (Test-Path 'go.mod') { 'go build -o dist/ .' }
        elseif (Test-Path 'Cargo.toml') { 'cargo install --path . --root dist --force' }
    if (-not $package) { throw 'No executable is possible here: it takes a .NET, Go or Rust application. Untick this output, or choose the Dockerfile.' }
    $package
}
# The cause on the last line, without the PowerShell stack: this is what the interface displays.
trap { Fail $_.Exception.Message; exit 1 }
function RefreshPath {
    if ($env:OS -eq 'Windows_NT') {
        $env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' + [Environment]::GetEnvironmentVariable('Path', 'User') + ';' + $env:Path
    }
}

$SettingsFile = Join-Path $FactoryHome 'settings.json'
if ($Engine -eq 'auto') {
    $saved = if (Test-Path $SettingsFile) { (Get-Content $SettingsFile -Raw | ConvertFrom-Json).engine }
    $found = $Engines.Keys | Where-Object { FindCli $_ } | Select-Object -First 1
    $keyed = $Engines.Keys | Where-Object { $Engines[$_].Key -and [Environment]::GetEnvironmentVariable($Engines[$_].Key) } | Select-Object -First 1
    $Engine = @($saved, $found, $keyed, 'copilot') | Where-Object { $_ } | Select-Object -First 1
}
$Ide = $Engine -eq 'ide'
$E = if ($Ide) { @{ Label = 'Copilot in the IDE' } } else { $Engines[$Engine] }
Write-Host "Engine: $($E.Label)   (to change it: -Engine copilot|claude|codex|gemini|ide)"

# ---------------------------------------------------------------- proxy
if ($Proxy) {
    $vars = [ordered]@{ HTTP_PROXY = $null; HTTPS_PROXY = $null; NO_PROXY = $null }
    if ($Proxy -ne 'none') {
        if ($Proxy -notmatch '://') { $Proxy = "http://$Proxy" }
        $uri = $null
        if (-not [Uri]::TryCreate($Proxy, 'Absolute', [ref]$uri) -or $uri.Scheme -notin 'http', 'https' -or -not $uri.Host) { throw 'Unreadable proxy. Expected form: http://host:port' }
        $vars.HTTP_PROXY = $vars.HTTPS_PROXY = $Proxy
        # The interface runs locally: it must never go through the proxy.
        $vars.NO_PROXY = (@('localhost', '127.0.0.1') + @("$NoProxy" -split '[,;\s]+' | Where-Object { $_ }) | Select-Object -Unique) -join ','
    }
    foreach ($v in $vars.Keys) {
        [Environment]::SetEnvironmentVariable($v, $vars[$v], 'Process')
        if (-not $CheckOnly) { [Environment]::SetEnvironmentVariable($v, $vars[$v], 'User') }
    }
    # Without the password, if any: the log is displayed and shared.
    if ($Proxy -eq 'none') { Ok 'proxy removed' } else { Ok "proxy $($uri.Host):$($uri.Port), except for $($vars.NO_PROXY)" }
}

# ---------------------------------------------------------------- 1. prerequisites
Step '1. Prerequisites'
$tools = @(
    @{ Cmd = 'git';    Id = 'Git.Git';                 Required = $true;  Min = 0;  Ver = { 0 } }
    @{ Cmd = 'node';   Id = 'OpenJS.NodeJS.LTS';       Required = $true;  Min = 22; Ver = { [int]((node --version) -replace '^v(\d+).*', '$1') } }
    @{ Cmd = 'dotnet'; Id = 'Microsoft.DotNet.SDK.10'; Required = $true;  Min = 10; Ver = { [int](@(dotnet --list-sdks | ForEach-Object { [int]($_ -replace '^(\d+).*', '$1') }) + 0 | Measure-Object -Maximum).Maximum } }
    @{ Cmd = 'gh';     Id = 'GitHub.cli';              Required = $false; Min = 0;  Ver = { 0 }; Why = 'open PRs from the interface' }
    @{ Cmd = 'uv';     Id = 'astral-sh.uv';            Required = $false; Min = 0;  Ver = { 0 }; Why = 'run the BMAD 7 skills' }
)
$blocking = 0
foreach ($t in $tools) {
    $good = (Has $t.Cmd) -and ((& $t.Ver) -ge $t.Min)
    if (-not $good -and $InstallMissing -and -not $CheckOnly -and (Has 'winget')) {
        Write-Host "  installing $($t.Id)"
        winget install --id $t.Id -e --accept-source-agreements --accept-package-agreements
        RefreshPath
        $good = (Has $t.Cmd) -and ((& $t.Ver) -ge $t.Min)
    }
    $min = if ($t.Min) { " $($t.Min)+" } else { '' }
    if ($good) { Ok "$($t.Cmd)$min" }
    elseif ($t.Required) { Fail "$($t.Cmd)$min is missing: winget install --id $($t.Id) -e"; $blocking++ }
    elseif (-not $RepoOnly) { Warn "$($t.Cmd) is missing, useful to $($t.Why): winget install --id $($t.Id) -e" }
}
if ((Has 'git') -and -not (git config user.email)) { Fail 'git has no identity: git config --global user.email / user.name'; $blocking++ }

if ($CheckOnly) {
    if ($Ide) { Ok 'no agent CLI needed' }
    elseif (FindCli $Engine) { Ok $Engine } else { Warn "$Engine will be installed by the script" }
    if (Has 'openspec') { Ok 'openspec' } else { Warn 'openspec will be installed by the script' }
    if ($blocking) { exit 1 } else { exit 0 }
}
if ($blocking) { throw "$blocking missing prerequisite(s). Fix them or run again with -InstallMissing." }

# ---------------------------------------------------------------- 2. CLI
Step "2. $($E.Label) and OpenSpec"
$npmHelp = 'npm failed. On a company machine, check the registry (npm config get registry) and the proxy.'
if ($Ide) { Ok 'no CLI to install: the agent is the IDE chat' }
else {
    $cli = FindCli $Engine
    $help = $E.Help
    if ($cli -and ((& $cli @help | Out-String) -match $E.Needs)) { Ok "$Engine already present: $cli" }
    else {
        Write-Host "  installing $($E.Label) (npm)"
        npm install -g "$($E.Package)@$($E.Version)" --no-fund --no-audit
        if ($LASTEXITCODE -ne 0 -and $E.Winget -and (Has 'winget')) {
            Warn 'npm failed, trying winget'
            winget install --id $E.Winget -e --accept-source-agreements --accept-package-agreements
        }
        RefreshPath
        $cli = FindCli $Engine
        if (-not $cli) { throw "$($E.Label) could not be installed. $npmHelp" }
        Ok "$Engine installed: $cli"
    }
}
$current = if (Has 'openspec') { "$(openspec --version)".Trim() } else { '' }
if ($current -eq $OpenSpecVersion) { Ok "openspec $current" }
else {
    npm install -g "@fission-ai/openspec@$OpenSpecVersion" --no-fund --no-audit
    if ($LASTEXITCODE -ne 0) { throw $npmHelp }
    RefreshPath; Ok "openspec $OpenSpecVersion"
}

# ---------------------------------------------------------------- 3. the blocking point
. (Join-Path $PSScriptRoot 'move-old-data.ps1')
MoveOldData $FactoryHome
if ($Ide) {
    Step '3. Checking tool called by the chat'
    $bin = Join-Path $FactoryHome 'bin'
    # A separate output: the open interface locks its own.
    $output = Join-Path $FactoryHome 'build'
    if ($RepoOnly -and (Test-Path (Join-Path $bin 'ForwardFactory.dll'))) { Ok 'already installed' }
    else {
    Native 'The build' { dotnet build (Join-Path $PSScriptRoot 'src') -c Release -o $output -v quiet --nologo | Out-Null }
    New-Item -ItemType Directory -Force $bin | Out-Null
    Copy-Item (Join-Path $output '*') $bin -Recurse -Force
    Ok "factory command installed: $bin"
    }
}
elseif ($SkipAgentTest) { Step '3. Agent test'; Warn 'test skipped' }
else {
    Step "3. Does $($E.Label) answer without an interface?"
    $probe = $E.Test
    # Outside any repo: the test must load neither skills nor project configuration.
    New-Item -ItemType Directory -Force $FactoryHome | Out-Null
    Push-Location $FactoryHome
    # Windows PowerShell turns any stderr line into a fatal error when the preference is Stop.
    $ErrorActionPreference = 'Continue'
    try { $answer = $null | & $cli @probe 2>&1 | ForEach-Object { "$_" } | Out-String; $code = $LASTEXITCODE }
    finally { $ErrorActionPreference = 'Stop'; Pop-Location }
    if ($code -eq 0 -and $answer -cmatch '\bOK\b') { Ok 'non-interactive mode works' }
    else {
        Fail "$($E.Label) does not answer. Its reply:"
        Write-Host ($answer.Trim() -replace '(?m)^', '        ')
        if ($Engine -eq 'copilot' -and $answer -match 'policy') {
            Write-Host '      Your organization does not allow Copilot CLI. Two solutions:'
            Write-Host '        1. ask the GitHub admin to enable the "Copilot CLI" policy'
            Write-Host '        2. if Copilot is allowed in your IDE, choose "Copilot in the IDE" (-Engine ide)'
            exit 1
        }
        Write-Host '      To check, in this order:'
        Write-Host "        1. not signed in: 'Sign in with my account' button in the interface, or $($E.Login)$(if ($E.Key) { ", or an API key (Installation page, or variable $($E.Key))" })"
        Write-Host "        2. $($E.Hint)"
        Write-Host '        3. company proxy or certificate'
        exit 1
    }
}
New-Item -ItemType Directory -Force $FactoryHome | Out-Null
WriteUtf8 $SettingsFile (@{ engine = $Engine } | ConvertTo-Json)

# ---------------------------------------------------------------- 4. target repo
if ($New -and -not $RepoPath) { throw '-New requires -RepoPath: the folder of the project to create.' }
if (-not $RepoPath) {
    Step 'Machine ready.'
    Write-Host '  Now equip a repo: .\start.ps1, then "New ticket".   Or: .\setup.ps1 -RepoPath <folder>'
    exit 0
}
New-Item -ItemType Directory -Force $FactoryHome, (Join-Path $FactoryHome 'holdouts') | Out-Null
if ($New) {
    Step "4. New project: $RepoPath"
    $name = (Split-Path $RepoPath -Leaf) -replace '[^A-Za-z0-9_.]', '_' -replace '^(?=\d)', '_'
    # The language's tool, checked before creating anything.
    $need = @{ python = 'python'; java = 'mvn'; go = 'go'; rust = 'cargo' }[$Template]
    # Run it, not just find it: Windows has a fake python that points to the Store.
    if ($need) {
        $works = $false
        if (Has $need) { try { & $need $(if ($need -eq 'go') { 'version' } else { '--version' }) 2>&1 | Out-Null; $works = $LASTEXITCODE -eq 0 } catch { } }
        if (-not $works) { throw "$need does not work on this machine. Install it, then run again." }
    }
    $target = if ($Framework) { @('-f', $Framework) } else { @() }
    if ($Template -eq 'other' -and -not $Test) { throw 'Give the test command: the factory uses it to judge the code.' }
    # The mark says this folder is ours: an interrupted installation is resumed, someone else's folder is never touched.
    $mark = Join-Path $RepoPath '.git/forward-factory-new'
    $resume = (Test-Path $mark) -and -not (git -C $RepoPath rev-list -n 1 --all)
    if ($resume) { Ok 'interrupted installation, resuming' }
    elseif (Test-Path $RepoPath) { throw "$RepoPath already exists. Delete it or choose another folder." }
    else { New-Item -ItemType Directory $RepoPath | Out-Null }
    Push-Location $RepoPath
    try {
        Native 'git init' { git init -q -b main }
        WriteUtf8 $mark ''
        $root = (Get-Location).ProviderPath
        function Put($file, $text) { $f = Join-Path $root $file; New-Item -ItemType Directory -Force (Split-Path $f) | Out-Null; WriteUtf8 $f ($text -replace "`r`n", "`n") }
        $pkg = $name.ToLowerInvariant() -replace '[^a-z0-9]+', '_' -replace '^_+|_+$', ''
        # Each skeleton is minimal: enough to build and pass a first test. The rest is the ticket's work.
        switch ($Template) {
            'node' {
                Put '.gitignore' "node_modules/`ndist/`n.env`n"
                Put 'package.json' "{`n  `"name`": `"$pkg`",`n  `"version`": `"0.1.0`",`n  `"private`": true,`n  `"type`": `"module`",`n  `"scripts`": {`n    `"test`": `"node --experimental-strip-types --test \`"test/**/*.test.ts\`"`"`n  }`n}`n"
                Put 'src/index.ts' "export const name = '$name';`n"
                Put 'test/index.test.ts' "import test from 'node:test';`nimport assert from 'node:assert/strict';`nimport { name } from '../src/index.ts';`n`ntest('project loads', () => assert.equal(name, '$name'));`n"
            }
            'python' {
                Put '.gitignore' "__pycache__/`n*.pyc`n.venv/`ndist/`n.env`n"
                Put 'pyproject.toml' "[project]`nname = `"$($pkg -replace '_', '-')`"`nversion = `"0.1.0`"`nrequires-python = `">=3.10`"`n"
                Put "$pkg/__init__.py" "NAME = `"$name`"`n"
                Put "$pkg/__main__.py" "from . import NAME`n`nprint(NAME)`n"
                Put 'tests/__init__.py' ''
                Put 'tests/test_project.py' "import unittest`n`nimport $pkg`n`n`nclass ProjectTest(unittest.TestCase):`n    def test_project_loads(self):`n        self.assertEqual($pkg.NAME, `"$name`")`n"
            }
            'go' {
                Put '.gitignore' "bin/`n.env`n"
                Put 'go.mod' "module $pkg`n`ngo 1.22`n"
                Put 'main.go' "package main`n`nimport `"fmt`"`n`nconst name = `"$name`"`n`nfunc main() {`n`tfmt.Println(name)`n}`n"
                Put 'main_test.go' "package main`n`nimport `"testing`"`n`nfunc TestProjectLoads(t *testing.T) {`n`tif name != `"$name`" {`n`t`tt.Fatal(name)`n`t}`n}`n"
            }
            'rust' {
                Put '.gitignore' "target/`n.env`n"
                Put 'Cargo.toml' "[package]`nname = `"$pkg`"`nversion = `"0.1.0`"`nedition = `"2021`"`n"
                Put 'Cargo.lock' "version = 3`n`n[[package]]`nname = `"$pkg`"`nversion = `"0.1.0`"`n"
                Put 'src/lib.rs' "pub const NAME: &str = `"$name`";`n"
                Put 'src/main.rs' "fn main() {`n    println!(`"{}`", $pkg::NAME);`n}`n"
                Put 'tests/project.rs' "#[test]`nfn project_loads() {`n    assert_eq!($pkg::NAME, `"$name`");`n}`n"
            }
            'java' {
                Put '.gitignore' "target/`n.env`n"
                Put 'pom.xml' "<project xmlns=`"http://maven.apache.org/POM/4.0.0`">`n  <modelVersion>4.0.0</modelVersion>`n  <groupId>$pkg</groupId>`n  <artifactId>$($pkg -replace '_', '-')</artifactId>`n  <version>0.1.0</version>`n  <properties>`n    <maven.compiler.release>17</maven.compiler.release>`n    <project.build.sourceEncoding>UTF-8</project.build.sourceEncoding>`n  </properties>`n  <dependencies>`n    <dependency>`n      <groupId>org.junit.jupiter</groupId>`n      <artifactId>junit-jupiter</artifactId>`n      <version>5.11.4</version>`n      <scope>test</scope>`n    </dependency>`n  </dependencies>`n  <build>`n    <plugins>`n      <plugin>`n        <artifactId>maven-surefire-plugin</artifactId>`n        <version>3.5.2</version>`n      </plugin>`n    </plugins>`n  </build>`n</project>`n"
                Put "src/main/java/$pkg/App.java" "package $pkg;`n`npublic final class App {`n    public static final String NAME = `"$name`";`n`n    public static void main(String[] args) {`n        System.out.println(NAME);`n    }`n}`n"
                Put "src/test/java/$pkg/AppTest.java" "package $pkg;`n`nimport static org.junit.jupiter.api.Assertions.assertEquals;`n`nimport org.junit.jupiter.api.Test;`n`nclass AppTest {`n    @Test`n    void projectLoads() {`n        assertEquals(`"$name`", App.NAME);`n    }`n}`n"
            }
            'other' { Put 'README.md' "# $name`n"; Put '.gitignore' ".env`n" }
            default {
                $lib = "src/$name/$name.csproj"
                $tests = "tests/$name.Tests/$name.Tests.csproj"
                Native 'dotnet new' { dotnet new gitignore --force | Out-Null }
                Native 'dotnet new' { dotnet new $Template -n $name -o "src/$name" --no-restore --force @target | Out-Null }
                Native 'dotnet new' { dotnet new xunit -n "$name.Tests" -o "tests/$name.Tests" --no-restore --force @target | Out-Null }
                Native 'dotnet add' { dotnet add $tests reference $lib | Out-Null }
                # Written here, without "dotnet sln add": since SDK 11, dotnet new already adds the project to the solution and the addition fails.
                Put "$name.slnx" "<Solution>`n  <Folder Name=`"/src/`">`n    <Project Path=`"$lib`" />`n  </Folder>`n  <Folder Name=`"/tests/`">`n    <Project Path=`"$tests`" />`n  </Folder>`n</Solution>`n"
            }
        }
    }
    finally { Pop-Location }
    if ($Docker) {
        # Two stages when there is a build, never root at run time. The agent evolves it with the software.
        $recipe = switch ($Template) {
            { $_ -in 'web', 'blazor', 'console' } {
                $net = [regex]::Match([IO.File]::ReadAllText((Join-Path $root "src/$name/$name.csproj")), 'net(\d+\.\d+)').Groups[1].Value
                $base = if ($Template -eq 'console') { 'runtime' } else { 'aspnet' }
                $port = if ($Template -eq 'console') { '' } else { "EXPOSE 8080`n" }
                "FROM mcr.microsoft.com/dotnet/sdk:$net AS build`nWORKDIR /src`nCOPY . .`nRUN dotnet publish src/$name/$name.csproj -c Release -o /app`n`nFROM mcr.microsoft.com/dotnet/${base}:$net`nWORKDIR /app`nCOPY --from=build /app .`nUSER `$APP_UID`n${port}ENTRYPOINT [`"dotnet`", `"$name.dll`"]`n"
            }
            'node' { "FROM node:22-slim`nWORKDIR /app`nCOPY package*.json ./`nRUN npm install --omit=dev`nCOPY src ./src`nUSER node`nENTRYPOINT [`"node`", `"--experimental-strip-types`", `"src/index.ts`"]`n" }
            'python' { "FROM python:3.13-slim`nWORKDIR /app`nENV PYTHONUNBUFFERED=1`nCOPY pyproject.toml ./`nCOPY $pkg ./$pkg`nUSER nobody`nENTRYPOINT [`"python`", `"-m`", `"$pkg`"]`n" }
            'go' { "FROM golang:1 AS build`nWORKDIR /src`nCOPY . .`nRUN CGO_ENABLED=0 go build -o /app .`n`nFROM gcr.io/distroless/static-debian12:nonroot`nCOPY --from=build /app /app`nENTRYPOINT [`"/app`"]`n" }
            'rust' { "FROM rust:1-slim-bookworm AS build`nWORKDIR /src`nCOPY . .`nRUN cargo build --release`n`nFROM debian:bookworm-slim`nCOPY --from=build /src/target/release/$pkg /usr/local/bin/app`nUSER nobody`nENTRYPOINT [`"app`"]`n" }
            'java' { "FROM maven:3-eclipse-temurin-17 AS build`nWORKDIR /src`nCOPY . .`nRUN mvn -q -B package -DskipTests`n`nFROM eclipse-temurin:17-jre`nCOPY --from=build /src/target/*.jar /app.jar`nUSER nobody`nENTRYPOINT [`"java`", `"-cp`", `"/app.jar`", `"$pkg.App`"]`n" }
        }
        if ($recipe) {
            Put 'Dockerfile' $recipe
            Put '.dockerignore' ".git`n.github`n.agents`n.claude`n.forward-factory`n.factory`nopenspec`n**/bin`n**/obj`n**/node_modules`n**/__pycache__`ntarget`n.env`n"
            Ok 'Dockerfile'
        }
        elseif ($Template -eq 'classlib') { Warn 'a library does not start: no Docker image'; $Docker = $false }
        # Other language: the agent writes the Dockerfile, the sensor requires it.
    }
    Ok "project $name ($Template)"
}
else { Step "4. Repo: $RepoPath" }

$RepoPath = (Resolve-Path $RepoPath).Path
$SetupBranch = 'forward-factory/setup'
if (-not (Test-Path (Join-Path $RepoPath '.git'))) {
    # A subfolder of a repo already has its history: creating a second one inside would break both.
    $parent = git -C $RepoPath rev-parse --show-toplevel 2>$null
    if ($LASTEXITCODE -eq 0 -and $parent) { throw "$RepoPath is inside the git repo $parent. Give that folder instead." }
    Push-Location $RepoPath
    try {
        Native 'git init' { git init -q -b main }
        # Before the first commit: no binaries, no dependencies, no secrets in the history.
        if (-not (Test-Path '.gitignore')) {
            WriteUtf8 (Join-Path $RepoPath '.gitignore') "bin/`nobj/`n.vs/`n*.user`nnode_modules/`n__pycache__/`n*.pyc`n.venv/`ntarget/`n.gradle/`n.env`n.env.*`n*.pfx`n*.p12`n*.pem`n*.key`n"
        }
        Native 'git add' { git -c core.safecrlf=false add -A }
        Native 'git commit' { git commit -q --allow-empty -m 'chore: initial state, before Forward Factory' }
        Ok "the folder had no Git: repo created, with a first commit of the existing code ($(@(git ls-files).Count) files)"
    }
    finally { Pop-Location }
}
Push-Location $RepoPath
try {
    if (-not $New -and (git status --porcelain)) { throw 'The repo has changes in progress. Commit or stash them first.' }

    # Repo equipped when the product was called Dark Factory.
    if ((git rev-parse -q --verify 'refs/heads/dark-factory/setup') -and -not (git rev-parse -q --verify "refs/heads/$SetupBranch")) {
        Native 'git branch' { git branch -m 'dark-factory/setup' $SetupBranch }
        $target = git config dark-factory.target
        if ($target) { Native 'git config' { git config forward-factory.target $target } }
    }

    # The original code does not move: everything the factory adds goes on its own branch, which the user merges or discards.
    if (-not $New -and $Commit) {
        $from = git symbolic-ref --short -q HEAD
        if (-not $from) { throw 'The repo is not on any branch. Switch to the main branch, then try again.' }
        if ($from -like 'factory/*') { throw "The repo is on the branch of a ticket, $from. Switch to the main branch, then try again." }
        if ($from -ne $SetupBranch) {
            # The main branch if known, otherwise the one the user is on.
            $main = @((git symbolic-ref --short -q refs/remotes/origin/HEAD) -replace '^origin/', '') + 'main', 'master' | Where-Object { $_ -and (git rev-parse -q --verify "refs/heads/$_") } | Select-Object -First 1
            if (-not $main) { $main = $from }
            Native 'git config' { git config forward-factory.target $main }
            if (git rev-parse -q --verify "refs/heads/$SetupBranch") {
                Native 'git switch' { git switch -q $SetupBranch }
                # Already merged, it only has to catch up with the main branch.
                git merge-base --is-ancestor $SetupBranch $main
                if ($LASTEXITCODE -eq 0) { Native 'git merge' { git merge -q --ff-only $main } }
            }
            else { Native 'git switch' { git switch -q -c $SetupBranch $main } }
            Ok "branch $SetupBranch, created from ${main}: $main is not modified"
        }
    }

    # Before touching the repo: without a build or test command, the factory has no way to judge the code.
    $sensors = @()
    if (-not (Test-Path 'factory.json')) {
        $files = @(git ls-files --cached --others --exclude-standard)
        # The file closest to the root: it drives the rest.
        function First($pattern) { $files | Where-Object { $_ -match $pattern } | Sort-Object { ($_ -split '/').Count }, { $_ } | Select-Object -First 1 }
        function Wrapper($file, $else) { if (Test-Path $file) { if ($env:OS -eq 'Windows_NT') { if ($file -eq 'gradlew') { 'gradlew.bat' } else { "$file.cmd" } } else { "sh $file" } } else { $else } }
        $sln = First '\.slnx?$'
        if (-not $sln) { $sln = First '\.csproj$' }
        $scripts = if (Test-Path 'package.json') { (Get-Content 'package.json' -Raw | ConvertFrom-Json).scripts }
        if ($Build -or $Test) {
            if ($Build) { $sensors += , @('build', $Build) }
            if ($Test) { $sensors += , @('tests', $Test) }
        }
        elseif ($sln) { $sensors = @(@('build', "dotnet build `"$sln`""), @('tests', "dotnet test `"$sln`" --no-build")) }
        elseif ($scripts.build -or ($scripts.test -and $scripts.test -notmatch 'no test specified')) {
            $sensors += , @('install', $(if (Test-Path 'package-lock.json') { 'npm ci' } else { 'npm install --no-package-lock' }))
            if ($scripts.build) { $sensors += , @('build', 'npm run build') }
            if ($scripts.test -and $scripts.test -notmatch 'no test specified') { $sensors += , @('tests', 'npm test') }
        }
        elseif (Test-Path 'Cargo.toml') { $sensors = @(@('build', 'cargo build'), @('tests', 'cargo test')) }
        elseif (Test-Path 'go.mod') { $sensors = @(@('build', 'go vet ./...'), @('tests', 'go test ./...')) }
        elseif (Test-Path 'pom.xml') { $sensors += , @('tests', "$(Wrapper 'mvnw' 'mvn') -q -B verify") }
        elseif ((Test-Path 'build.gradle') -or (Test-Path 'build.gradle.kts')) { $sensors += , @('tests', "$(Wrapper 'gradlew' 'gradle') build --console=plain") }
        elseif (First '\.py$') {
            $config = 'pyproject.toml', 'setup.cfg', 'tox.ini', 'pytest.ini', 'requirements.txt', 'requirements-dev.txt' | Where-Object { Test-Path $_ }
            $pytest = (Test-Path 'pytest.ini') -or (First '(^|/)conftest\.py$') -or ($config -and (Select-String -Path $config -Pattern 'pytest' -Quiet))
            if ($pytest) { $sensors += , @('tests', 'python -m pytest -q') }
            elseif (First '(^|/)test[^/]*\.py$') { $sensors += , @('tests', 'python -m unittest -v') }
        }
        if (-not $sensors) { throw 'How to build and test this software was not recognized. Give its build and test commands.' }
    }

    if ($Exe) { ExeCommand | Out-Null }

    if (Test-Path 'openspec/config.yaml') { Ok 'OpenSpec already initialized' }
    else {
        # The skills go in .agents/skills, read by all four engines: the repo does not depend on each person's choice.
        Native 'openspec init' { openspec init --tools 'github-copilot,claude,codex,gemini' --scope project --no-copilot-cloud --no-animation --force | Out-Null }
        Ok 'OpenSpec initialized'
    }

    # The old names go, the history of the project stays. Signed reports are not touched.
    $renamed = Test-Path '.dark-factory/factory.cmd'
    if (Test-Path '.dark-factory') {
        New-Item -ItemType Directory -Force '.forward-factory/history' | Out-Null
        foreach ($t in @(Get-ChildItem '.dark-factory/history' -Directory -ErrorAction SilentlyContinue)) {
            if (-not (Test-Path ".forward-factory/history/$($t.Name)")) { Native 'git mv' { git mv ".dark-factory/history/$($t.Name)" ".forward-factory/history/$($t.Name)" } }
        }
        Native 'git rm' { git rm -rq --ignore-unmatch '.dark-factory' '.github/hooks/dark-factory.json' '.github/prompts/dark-factory.prompt.md' '.github/agents/dark-factory*.agent.md' }
        if (Test-Path '.dark-factory') { Remove-Item '.dark-factory' -Recurse -Force }
        Ok 'files of the previous version replaced, history kept'
    }
    if (Test-Path '.github/workflows/dark-factory.yml') {
        Native 'git mv' { git mv '.github/workflows/dark-factory.yml' '.github/workflows/forward-factory.yml' }
    }

    foreach ($f in 'factory.json', '.dockerignore', '.github/workflows/forward-factory.yml') {
        if (-not (Test-Path $f)) { continue }
        $file = Join-Path $RepoPath $f
        $text = [IO.File]::ReadAllText($file)
        if ($text -match 'dark.factory') { WriteUtf8 $file (($text -replace 'Dark Factory', 'Forward Factory') -replace 'dark-factory', 'forward-factory') }
    }

    if ($Ide -or $renamed) {
        # Only the factory's files are written: the rest of .github is not touched.
        Copy-Item (Join-Path $PSScriptRoot 'ide/*') $RepoPath -Recurse -Force
        if ($env:OS -ne 'Windows_NT') { Copy-Item (Join-Path $PSScriptRoot 'ide/.github'), (Join-Path $PSScriptRoot 'ide/.forward-factory') $RepoPath -Recurse -Force }
        Ok 'agents, hooks and command placed in .github and .forward-factory'
    }

    if ($SkipBmad) { Warn 'BMAD skipped' }
    elseif ((Test-Path '.agents/skills/bmad') -and (Test-Path '.agents/skills/bmad-tea')) { Ok 'BMAD already installed, with Test Architect' }
    elseif (Test-Path '.agents/skills/bmad') {
        # Repo equipped before Test Architect arrived: only this module is added, the rest of BMAD is not touched.
        $tea = @(Get-ChildItem (Join-Path $PSScriptRoot 'bmad/skills') -Directory | Where-Object { $_.Name -like 'bmad-tea*' -or $_.Name -eq 'bmod-tea' })
        foreach ($s in $tea) { if (-not (Test-Path ".agents/skills/$($s.Name)")) { Copy-Item $s.FullName '.agents/skills' -Recurse -Force } }
        Copy-Item (Join-Path $PSScriptRoot 'bmad/LICENSE-TEA') '.agents/LICENSE-bmad-tea'
        if (Test-Path 'skills-lock.json') {
            $lock = Get-Content 'skills-lock.json' -Raw -Encoding UTF8 | ConvertFrom-Json
            $ours = Get-Content (Join-Path $PSScriptRoot 'bmad/skills-lock.json') -Raw -Encoding UTF8 | ConvertFrom-Json
            foreach ($s in $tea) { if ($lock.skills -and -not $lock.skills.($s.Name)) { $lock.skills | Add-Member -NotePropertyName $s.Name -NotePropertyValue $ours.skills.($s.Name) } }
            [IO.File]::WriteAllText((Join-Path (Get-Location).Path 'skills-lock.json'), ($lock | ConvertTo-Json -Depth 10) + "`n")
        }
        Ok 'BMAD Test Architect added'
    }
    else {
        # Copy bundled in bmad/: the official installer clones github.com, which many corporate networks block.
        New-Item -ItemType Directory -Force '.agents/skills' | Out-Null
        Copy-Item (Join-Path $PSScriptRoot 'bmad/skills/*') '.agents/skills' -Recurse -Force
        Copy-Item (Join-Path $PSScriptRoot 'bmad/LICENSE') '.agents/LICENSE-bmad'
        Copy-Item (Join-Path $PSScriptRoot 'bmad/LICENSE-TEA') '.agents/LICENSE-bmad-tea'
        if (-not (Test-Path 'skills-lock.json')) { Copy-Item (Join-Path $PSScriptRoot 'bmad/skills-lock.json') . }
        Ok 'BMAD installed, with Test Architect'
    }

    if ($SkipEgm) { Warn 'EGM skipped' }
    elseif (Test-Path '.agents/skills/egm') { Ok 'EGM already installed' }
    else {
        # Its skills read ../../resources and ../../agents: .agents is their root, the files stay as Google wrote them.
        New-Item -ItemType Directory -Force '.agents' | Out-Null
        Copy-Item (Join-Path $PSScriptRoot 'egm/agents-root/*') '.agents' -Recurse -Force
        Copy-Item (Join-Path $PSScriptRoot 'egm/LICENSE') '.agents/LICENSE-egm'
        Ok 'EGM installed (/egm in the chat)'
    }

    if (Test-Path 'factory.json') { Ok 'factory.json present' }
    else {
        $lines = ($sensors | ForEach-Object { "    { `"name`": `"$($_[0])`", `"command`": $(ConvertTo-Json $_[1] -Compress) }" }) -join ",`n"
        # What the agent may run by itself: the tools of the sensors, nothing else.
        $allow = (@('write') + @($sensors | ForEach-Object { "shell($(($_[1] -split '\s+')[0]):*)" }) + 'shell(openspec:*)' | Select-Object -Unique | ForEach-Object { ConvertTo-Json $_ -Compress }) -join ', '
        WriteUtf8 (Join-Path $RepoPath 'factory.json') @"
{
  // Each sensor must be fast, deterministic and GREEN before starting a ticket.
  "sensors": [
$lines
  ],
  // Hidden acceptance tests (Golden Master) are given on the page. Or share a file of them, outside the repo:
  // "holdout": { "command": "software-command {args}", "cases": "~/.forward-factory/holdouts/myapp.json" },
  // What the agent may change. From the first zone on, any file not mentioned is off limits:
  // "zones": [{ "path": "src/Payment/**", "color": "red" }, { "path": "**", "color": "green" }],
  "allowTools": [$allow],
  "locked": ["*Test*/**", "*test*/**", "*.test.*", "*.spec.*", "*_test.*", "*test_*.py"],
  "maxIterations": 5,
  "maxCreditsPerSession": 100,
  "maxCreditsPerRun": 500,
  "maxUsdPerSession": 3,
  "maxUsdPerRun": 10,
  "maxTokensPerRun": 2000000,
  "models": { "spec": null, "code": null, "review": null }
}
"@
        Ok 'factory.json created, review the sensor commands'
    }

    if ($Exe -and [IO.File]::ReadAllText((Join-Path $RepoPath 'factory.json')) -notmatch '"name"\s*:\s*"executable"') {
        $package = ExeCommand
        AddSensor 'executable' $package
        $ignore = Join-Path $RepoPath '.gitignore'
        $rules = if (Test-Path $ignore) { [IO.File]::ReadAllText($ignore) } else { '' }
        if ($rules -notmatch '(?m)^/?dist/?\s*$') { WriteUtf8 $ignore ($rules.TrimEnd() + "`n`n# Executable produced by the factory`n/dist/`n") }
        Ok 'executable produced in dist/ on every check'
    }
    $image = ((Split-Path $RepoPath -Leaf).ToLowerInvariant() -replace '[^a-z0-9]+', '-').Trim('-')
    $config = [IO.File]::ReadAllText((Join-Path $RepoPath 'factory.json'))
    if ($Docker -and $config -notmatch '"requires"\s*:\s*"docker"') {
        AddSensor 'docker' "docker build -t $image ." 'docker'
        Ok 'Dockerfile verified on every check, if Docker runs on this machine'
    }
    $config = [IO.File]::ReadAllText((Join-Path $RepoPath 'factory.json'))
    if ($Ci -and (Test-Path '.github/workflows/forward-factory.yml')) { Ok 'CI already in place' }
    elseif ($Ci) {
        $steps = @((($config -split "`n" | Where-Object { $_ -notmatch '^\s*//' }) -join "`n" | ConvertFrom-Json).sensors)
        # The runners are on Linux.
        $commands = $steps | ForEach-Object { ($_.command -replace '^mvnw\.cmd', 'sh mvnw') -replace '^gradlew\.bat', 'sh gradlew' }
        $setup = switch -Regex ($commands -join "`n") {
            '(?m)^dotnet' {
                $proj = @(git ls-files --cached --others --exclude-standard '*.csproj' '*.props') | ForEach-Object { [IO.File]::ReadAllText((Join-Path $RepoPath $_)) }
                $net = [regex]::Matches(($proj -join "`n"), 'net(\d+)\.0') | ForEach-Object { [int]$_.Groups[1].Value } | Sort-Object -Unique
                if (-not $net) { $net = 10 }
                "      - uses: actions/setup-dotnet@v6`n        with:`n          dotnet-version: |`n" + (($net | ForEach-Object { "            $_.0.x" }) -join "`n") + "`n"
            }
            '(?m)^npm' { "      - uses: actions/setup-node@v7`n        with:`n          node-version: 22`n" }
            '(?m)^python' {
                "      - uses: actions/setup-python@v7`n        with:`n          python-version: '3.13'`n"
                if (Test-Path 'requirements.txt') { "      - run: pip install -r requirements.txt`n" }
                if ($commands -match 'pytest') { "      - run: pip install pytest`n" }
            }
            '(?m)^go ' { "      - uses: actions/setup-go@v7`n        with:`n          go-version: stable`n" }
            '(?m)^(mvn|gradle|sh mvnw|sh gradlew)' { "      - uses: actions/setup-java@v6`n        with:`n          distribution: temurin`n          java-version: 17`n" }
        }
        $package = $steps | Where-Object { $_.name -eq 'executable' }
        $steps = @($steps | Where-Object { $_.name -ne 'executable' })
        $binary = if (-not $package) { '' } else { "`n  # After the merge: one executable per system, to download from the page of the run.`n  executable:`n    needs: checks`n    if: github.event_name == 'push'`n    strategy:`n      matrix:`n        os: [windows-latest, ubuntu-latest]`n    runs-on: `${{ matrix.os }}`n    steps:`n      - uses: actions/checkout@v7`n" + ($setup -join '') + "      - run: |`n          $($package.command)`n      - uses: actions/upload-artifact@v7`n        with:`n          name: $image-`${{ matrix.os }}`n          path: dist/`n" }
        $publish = if ($config -notmatch '"requires"\s*:\s*"docker"') { '' } else { @'

  # After the merge only: the validated image goes to the repo's registry.
  image:
    needs: checks
    if: github.event_name == 'push'
    runs-on: ubuntu-latest
    permissions:
      contents: read
      packages: write
    steps:
      - uses: actions/checkout@v7
      - name: publish
        env:
          TOKEN: ${{ github.token }}
        run: |
          image="ghcr.io/${GITHUB_REPOSITORY,,}"
          echo "$TOKEN" | docker login ghcr.io -u "$GITHUB_ACTOR" --password-stdin
          docker build -t "$image:$GITHUB_SHA" -t "$image:latest" .
          docker push --all-tags "$image"
'@ -replace "`r", '' }
        $run = foreach ($step in $steps) { "      - name: $($step.name)`n        run: |`n          $(($step.command -replace '^mvnw\.cmd', 'sh mvnw') -replace '^gradlew\.bat', 'sh gradlew')`n" }
        $branch = git config forward-factory.target
        if (-not $branch) { $branch = git symbolic-ref --short HEAD }
        New-Item -ItemType Directory -Force '.github/workflows' | Out-Null
        WriteUtf8 (Join-Path $RepoPath '.github/workflows/forward-factory.yml') ("# The same checks as factory.json, replayed away from the author's machine.`nname: Forward Factory`non:`n  pull_request:`n  push:`n    branches: ['$branch']`npermissions:`n  contents: read`njobs:`n  checks:`n    runs-on: ubuntu-latest`n    steps:`n      - uses: actions/checkout@v7`n" + ($setup -join '') + ($run -join '') + $binary + $publish)
        Ok 'GitHub Actions CI'
    }

    if ($New -or $Commit) {
        Native 'git add' { git -c core.safecrlf=false add -A }
        git diff --cached --quiet
        if ($LASTEXITCODE -ne 0) { Native 'git commit' { git commit -q -m 'chore: set up Forward Factory' }; Ok 'repo committed, nothing was pushed' }
    }
}
finally { Pop-Location }

$repos = Join-Path $FactoryHome 'repos.txt'
$known = @($RepoPath) + @(if (Test-Path $repos) { Get-Content $repos -Encoding UTF8 }) | Select-Object -Unique
WriteUtf8 $repos (($known -join "`n") + "`n")

Step 'Done.'
if (-not $New -and -not $Commit) { Write-Host '  Review then commit factory.json, openspec/, .agents/, skills-lock.json, and .github/ and .forward-factory/ if they were added: the factory starts from the last commit.' }
if ($Ide) {
    Write-Host "  1. Open $RepoPath in VS Code (accept to trust the folder) or Visual Studio 2026."
    Write-Host '  2. In the Copilot chat, choose the "Forward Factory" agent and write your ticket.'
}
else { Write-Host '  Then run: .\start.ps1' }
