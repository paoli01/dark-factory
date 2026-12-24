<#
.SYNOPSIS
  Prépare un poste Windows pour Dark Factory : outils, CLI d'agent, OpenSpec, BMAD, puis le repo cible.
  L'interface appelle ce même script depuis la page Installation.
.EXAMPLE
  .\setup.ps1 -CheckOnly                      # diagnostic, ne modifie rien
  .\setup.ps1 -Demo                           # crée un repo de démo prêt à l'emploi
  .\setup.ps1 -RepoPath C:\src\MonApp         # équipe un repo existant
  .\setup.ps1 -Demo -Engine claude            # copilot, claude, codex ou gemini
  .\setup.ps1 -Demo -InstallMissing           # installe aussi git, Node, .NET... via winget
#>
[CmdletBinding()]
param(
    [string]$RepoPath,
    # auto : le choix précédent, sinon le premier CLI présent, sinon celui dont la clé API est dans l'environnement, sinon Copilot.
    [ValidateSet('auto', 'copilot', 'claude', 'codex', 'gemini')][string]$Engine = 'auto',
    [switch]$Demo,
    [switch]$CheckOnly,
    [switch]$InstallMissing,
    [switch]$SkipBmad,
    [Alias('SkipCopilotTest')][switch]$SkipAgentTest
)
$ErrorActionPreference = 'Stop'
$env:OPENSPEC_TELEMETRY = '0'
# Lancé par l'interface, qui lit de l'UTF-8.
if ([Console]::IsOutputRedirected) { try { [Console]::OutputEncoding = New-Object Text.UTF8Encoding $false } catch { } }

# Versions avec lesquelles l'ensemble a été testé. À monter ici, en un seul endroit.
$OpenSpecVersion = '2.4.2'
$BmadVersion     = '7.3.0'
# Needs : option dont l'usine a besoin, absente des vieilles versions.
$Engines = [ordered]@{
    copilot = @{ Label = 'Copilot CLI'; Package = '@github/copilot'; Version = '1.0.129'; Winget = 'GitHub.Copilot'; Key = $null
        Help = @('help'); Needs = '--usage-output-file'; Login = 'copilot login'
        Test = @('-p', 'Reply with the single word OK.', '-s', '--no-ask-user', '--no-color', '--max-ai-credits', '30')
        Hint = 'la policy "Copilot CLI" est désactivée par l''organisation : demande à l''admin GitHub' }
    claude  = @{ Label = 'Claude Code'; Package = '@anthropic-ai/claude-code'; Version = '2.1.358'; Winget = 'Anthropic.ClaudeCode'; Key = 'ANTHROPIC_API_KEY'
        Help = @('--help'); Needs = '--max-budget-usd'; Login = 'claude auth login'
        Test = @('-p', 'Reply with the single word OK.', '--no-session-persistence', '--max-budget-usd', '0.50', '--tools', 'Read')
        Hint = 'clé refusée ou compte sans crédit : vérifie sur platform.claude.com' }
    codex   = @{ Label = 'Codex CLI'; Package = '@openai/codex'; Version = '0.180.0'; Winget = $null; Key = 'CODEX_API_KEY'
        Help = @('exec', '--help'); Needs = '--output-last-message'; Login = 'codex login'
        Test = @('exec', 'Reply with the single word OK.', '--ephemeral', '--skip-git-repo-check', '--sandbox', 'read-only', '--color', 'never')
        Hint = 'clé refusée ou compte sans crédit : vérifie sur platform.openai.com' }
    gemini  = @{ Label = 'Gemini CLI'; Package = '@google/gemini-cli'; Version = '0.74.1'; Winget = $null; Key = 'GEMINI_API_KEY'
        Help = @('--help'); Needs = '--policy'; Login = 'gemini'
        Test = @('-p', 'Reply with the single word OK.', '--skip-trust', '--output-format', 'text')
        Hint = 'clé refusée ou quota épuisé : vérifie sur aistudio.google.com' }
}

$FactoryHome = if ($env:DARK_FACTORY_HOME) { $env:DARK_FACTORY_HOME } else { Join-Path $HOME '.dark-factory' }

function Step($t) { Write-Host "`n$t" -ForegroundColor Yellow }
function Ok($t)   { Write-Host "  OK  $t" -ForegroundColor Green }
function Warn($t) { Write-Host "  !   $t" -ForegroundColor DarkYellow }
function Fail($t) { Write-Host "  KO  $t" -ForegroundColor Red }
function Has($c)  { [bool](Get-Command $c -ErrorAction SilentlyContinue) }
# L'extension VS Code pose dans le PATH de son terminal un lanceur « copilot » qui propose seulement d'installer le CLI.
# Il ne compte pas comme une installation, et il attendrait une réponse au clavier.
function FindCli($Name) {
    Get-Command $Name -All -CommandType Application -ErrorAction SilentlyContinue |
        Where-Object { $_.Source -notmatch 'globalStorage' } | Select-Object -First 1 -ExpandProperty Source
}
function Native([string]$What, [scriptblock]$Cmd) {
    & $Cmd
    if ($LASTEXITCODE -ne 0) { throw "$What a échoué (code $LASTEXITCODE)." }
}
function WriteUtf8($Path, $Text) { [IO.File]::WriteAllText($Path, $Text, (New-Object Text.UTF8Encoding $false)) }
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
$E = $Engines[$Engine]
Write-Host "Moteur : $($E.Label)   (pour en changer : -Engine copilot|claude|codex|gemini)"

# ---------------------------------------------------------------- 1. prérequis
Step '1. Prérequis'
$tools = @(
    @{ Cmd = 'git';    Id = 'Git.Git';                 Required = $true;  Min = 0;  Ver = { 0 } }
    @{ Cmd = 'node';   Id = 'OpenJS.NodeJS.LTS';       Required = $true;  Min = 22; Ver = { [int]((node --version) -replace '^v(\d+).*', '$1') } }
    @{ Cmd = 'dotnet'; Id = 'Microsoft.DotNet.SDK.10'; Required = $true;  Min = 10; Ver = { [int](@(dotnet --list-sdks | ForEach-Object { [int]($_ -replace '^(\d+).*', '$1') }) + 0 | Measure-Object -Maximum).Maximum } }
    @{ Cmd = 'gh';     Id = 'GitHub.cli';              Required = $false; Min = 0;  Ver = { 0 }; Why = 'ouvrir les PR depuis l''interface' }
    @{ Cmd = 'uv';     Id = 'astral-sh.uv';            Required = $false; Min = 0;  Ver = { 0 }; Why = 'exécuter les skills BMAD 7' }
)
$blocking = 0
foreach ($t in $tools) {
    $good = (Has $t.Cmd) -and ((& $t.Ver) -ge $t.Min)
    if (-not $good -and $InstallMissing -and -not $CheckOnly -and (Has 'winget')) {
        Write-Host "  installation de $($t.Id)"
        winget install --id $t.Id -e --accept-source-agreements --accept-package-agreements
        RefreshPath
        $good = (Has $t.Cmd) -and ((& $t.Ver) -ge $t.Min)
    }
    $min = if ($t.Min) { " $($t.Min)+" } else { '' }
    if ($good) { Ok "$($t.Cmd)$min" }
    elseif ($t.Required) { Fail "$($t.Cmd)$min manque : winget install --id $($t.Id) -e"; $blocking++ }
    else { Warn "$($t.Cmd) manque, utile pour $($t.Why) : winget install --id $($t.Id) -e" }
}
if ((Has 'git') -and -not (git config user.email)) { Fail 'git n''a pas d''identité : git config --global user.email / user.name'; $blocking++ }

if ($CheckOnly) {
    if (FindCli $Engine) { Ok $Engine } else { Warn "$Engine sera installé par le script" }
    if (Has 'openspec') { Ok 'openspec' } else { Warn 'openspec sera installé par le script' }
    if ($blocking) { exit 1 } else { exit 0 }
}
if ($blocking) { throw "$blocking prérequis manquant(s). Corrige ou relance avec -InstallMissing." }

# ---------------------------------------------------------------- 2. CLI
Step "2. $($E.Label) et OpenSpec"
$npmHelp = 'npm a échoué. Sur un poste d''entreprise, vérifie le registre (npm config get registry) et le proxy.'
$cli = FindCli $Engine
$help = $E.Help
if ($cli -and ((& $cli @help | Out-String) -match $E.Needs)) { Ok "$Engine déjà présent : $cli" }
else {
    Write-Host "  installation de $($E.Label) (npm)"
    npm install -g "$($E.Package)@$($E.Version)" --no-fund --no-audit
    if ($LASTEXITCODE -ne 0 -and $E.Winget -and (Has 'winget')) {
        Warn 'npm a échoué, essai par winget'
        winget install --id $E.Winget -e --accept-source-agreements --accept-package-agreements
    }
    RefreshPath
    $cli = FindCli $Engine
    if (-not $cli) { throw "$($E.Label) n'a pas pu être installé. $npmHelp" }
    Ok "$Engine installé : $cli"
}
$current = if (Has 'openspec') { "$(openspec --version)".Trim() } else { '' }
if ($current -eq $OpenSpecVersion) { Ok "openspec $current" }
else {
    npm install -g "@fission-ai/openspec@$OpenSpecVersion" --no-fund --no-audit
    if ($LASTEXITCODE -ne 0) { throw $npmHelp }
    RefreshPath; Ok "openspec $OpenSpecVersion"
}

# ---------------------------------------------------------------- 3. le point bloquant
Step "3. $($E.Label) répond-il sans interface ?"
if ($SkipAgentTest) { Warn 'test sauté' }
else {
    $test = $E.Test
    # Hors de tout repo : le test ne doit charger ni skills ni configuration de projet.
    New-Item -ItemType Directory -Force $FactoryHome | Out-Null
    Push-Location $FactoryHome
    # Windows PowerShell transforme la moindre ligne de stderr en erreur fatale quand la préférence est Stop.
    $ErrorActionPreference = 'Continue'
    try { $answer = $null | & $cli @test 2>&1 | Out-String; $code = $LASTEXITCODE }
    finally { $ErrorActionPreference = 'Stop'; Pop-Location }
    if ($code -eq 0 -and $answer -cmatch '\bOK\b') { Ok 'mode non interactif opérationnel' }
    else {
        Fail "$($E.Label) ne répond pas. Sa réponse :"
        Write-Host ($answer.Trim() -replace '(?m)^', '        ')
        Write-Host '      À vérifier, dans l''ordre :'
        Write-Host "        1. pas connecté : bouton « Se connecter » de l'interface, ou $($E.Login)$(if ($E.Key) { ", ou une clé API (page Installation, ou variable $($E.Key))" })"
        Write-Host "        2. $($E.Hint)"
        Write-Host '        3. proxy ou certificat d''entreprise'
        Write-Host '      Pour voir l''interface en attendant : .\setup.ps1 -Demo -SkipAgentTest puis .\start.ps1 -DryRun'
        exit 1
    }
}
New-Item -ItemType Directory -Force $FactoryHome | Out-Null
WriteUtf8 $SettingsFile (@{ engine = $Engine } | ConvertTo-Json)

# ---------------------------------------------------------------- 4. repo cible
if (-not $Demo -and -not $RepoPath) {
    Step 'Poste prêt.'
    Write-Host '  Équipe maintenant un repo : .\setup.ps1 -Demo   ou   .\setup.ps1 -RepoPath <dossier>'
    exit 0
}
New-Item -ItemType Directory -Force $FactoryHome, (Join-Path $FactoryHome 'holdouts') | Out-Null
if ($Demo) {
    if (-not $RepoPath) { $RepoPath = Join-Path $HOME 'dark-factory-demo' }
    Step "4. Repo de démo : $RepoPath"
    if (Test-Path $RepoPath) { throw "$RepoPath existe déjà. Supprime-le ou passe -RepoPath." }
    Copy-Item (Join-Path $PSScriptRoot 'demo') $RepoPath -Recurse
    Move-Item (Join-Path $RepoPath 'gitignore.txt') (Join-Path $RepoPath '.gitignore')
    Copy-Item (Join-Path $PSScriptRoot 'demo-holdout/demo.json') (Join-Path $FactoryHome 'holdouts/demo.json') -Force
    Native 'git init' { git -C $RepoPath init -q -b main }
}
else { Step "4. Repo : $RepoPath" }

$RepoPath = (Resolve-Path $RepoPath).Path
if (-not (Test-Path (Join-Path $RepoPath '.git'))) { throw "$RepoPath n'est pas la racine d'un repo git." }
Push-Location $RepoPath
try {
    if (-not $Demo -and (git status --porcelain)) { throw 'Le repo a des modifications en cours. Commite ou remise-les avant.' }

    if (Test-Path 'openspec/config.yaml') { Ok 'OpenSpec déjà initialisé' }
    else {
        # Les skills vont dans .agents/skills, lu par les quatre moteurs : le repo ne dépend pas du choix de chacun.
        Native 'openspec init' { openspec init --tools github-copilot,claude,codex,gemini --scope project --no-copilot-cloud --no-animation --force | Out-Null }
        Ok 'OpenSpec initialisé'
    }

    if ($SkipBmad) { Warn 'BMAD sauté' }
    elseif (Test-Path '.agents/skills/bmad') { Ok 'BMAD déjà installé' }
    else {
        npx -y "bmad-method@$BmadVersion" install --directory . --modules method --tools github-copilot --yes --copy --no-telemetry | Out-Null
        if ($LASTEXITCODE -eq 0) { Ok 'BMAD installé' } else { Warn 'BMAD n''a pas pu s''installer. L''usine fonctionne sans.' }
    }

    if (Test-Path 'factory.json') { Ok 'factory.json présent' }
    else {
        $sln = @(Get-ChildItem -File | Where-Object { $_.Extension -in '.slnx', '.sln' })
        $target = if ($sln.Count) { ' \"' + $sln[0].Name + '\"' } else { '' }
        WriteUtf8 (Join-Path $RepoPath 'factory.json') @"
{
  // Chaque capteur doit être rapide, déterministe et VERT avant de lancer un ticket.
  "sensors": [
    { "name": "build", "command": "dotnet build$target" },
    { "name": "tests", "command": "dotnet test$target --no-build" }
  ],
  // Golden master hors du repo. Décommente quand tu as capturé des cas entrée/sortie :
  // "holdout": { "command": "dotnet run --no-build --project src/MonApp -- {args}", "cases": "~/.dark-factory/holdouts/monapp.json" },
  "locked": ["*Test*/**", "*test*/**"],
  "maxIterations": 5,
  "maxCreditsPerSession": 100,
  "maxCreditsPerRun": 500,
  "maxUsdPerSession": 3,
  "maxUsdPerRun": 10,
  "maxTokensPerRun": 2000000,
  "models": { "spec": null, "code": null, "review": null }
}
"@
        Ok 'factory.json créé, relis les commandes des capteurs'
    }

    if ($Demo) {
        Native 'git add' { git add -A }
        Native 'git commit' { git commit -q -m 'chore: repo de démo Dark Factory' }
        Ok 'repo de démo commité'
    }
}
finally { Pop-Location }

$repos = Join-Path $FactoryHome 'repos.txt'
$known = @($RepoPath) + @(if (Test-Path $repos) { Get-Content $repos -Encoding UTF8 }) | Select-Object -Unique
WriteUtf8 $repos (($known -join "`n") + "`n")

Step 'Terminé.'
if (-not $Demo) { Write-Host '  Relis puis commite factory.json, openspec/, .agents/ et skills-lock.json : l''usine part du dernier commit.' }
Write-Host '  Lance ensuite : .\start.ps1'
