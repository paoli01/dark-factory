<#
.SYNOPSIS
  Prépare un poste Windows pour Dark Factory : outils, CLI d'agent, OpenSpec, BMAD, puis le repo cible.
  L'interface appelle ce même script depuis la page Installation.
.EXAMPLE
  .\setup.ps1 -CheckOnly                      # diagnostic, ne modifie rien
  .\setup.ps1 -Demo                           # crée un repo de démo prêt à l'emploi
  .\setup.ps1 -RepoPath C:\src\MonApp         # équipe un repo existant
  .\setup.ps1 -Demo -Engine claude            # copilot, claude, codex ou gemini
  .\setup.ps1 -Demo -Engine ide               # Copilot dans VS Code ou Visual Studio, sans aucun CLI
  .\setup.ps1 -RepoPath C:\src\Neuf -New -Template python   # crée un projet vide, prêt pour l'usine
  .\setup.ps1 -RepoPath C:\src\App -Build 'make' -Test 'make test'   # tout autre langage
  .\setup.ps1 -Demo -InstallMissing           # installe aussi git, Node, .NET... via winget
  .\setup.ps1 -Demo -Proxy http://proxy:8080 -NoProxy .interne.exemple.com   # derrière un proxy, -Proxy none pour le retirer
#>
[CmdletBinding()]
param(
    [string]$RepoPath,
    # auto : le choix précédent, sinon le premier CLI présent, sinon celui dont la clé API est dans l'environnement, sinon Copilot.
    [ValidateSet('auto', 'copilot', 'claude', 'codex', 'gemini', 'ide')][string]$Engine = 'auto',
    [switch]$Demo,
    [switch]$New,
    # Type du nouveau logiciel.
    [ValidateSet('classlib', 'console', 'web', 'blazor', 'node', 'python', 'java', 'go', 'rust', 'other')][string]$Template = 'classlib',
    # Commandes de build et de tests, pour tout langage que le script ne reconnaît pas seul.
    [string]$Build,
    [string]$Test,
    # Commite la mise en place dans un repo existant, sur la branche courante. Rien n'est poussé.
    [switch]$Commit,
    # Les outils sont déjà là : ne prépare que le repo. L'interface s'en sert à chaque ticket.
    [switch]$RepoOnly,
    [switch]$CheckOnly,
    [switch]$InstallMissing,
    [switch]$SkipBmad,
    [switch]$SkipEgm,
    # http://hote:port, posé dans les variables d'environnement de l'utilisateur. 'none' les retire.
    [string]$Proxy,
    # Adresses à joindre sans proxy, séparées par des virgules : registre npm interne, GitHub Enterprise...
    [string]$NoProxy,
    [Alias('SkipCopilotTest')][switch]$SkipAgentTest
)
$ErrorActionPreference = 'Stop'
if ($RepoOnly) { $InstallMissing = $false; $SkipAgentTest = $true }
$env:OPENSPEC_TELEMETRY = '0'
$env:NO_COLOR = '1'
# Lancé par l'interface, qui lit de l'UTF-8.
if ([Console]::IsOutputRedirected) { try { [Console]::OutputEncoding = New-Object Text.UTF8Encoding $false } catch { } }

# Versions avec lesquelles l'ensemble a été testé. À monter ici, en un seul endroit.
$OpenSpecVersion = '2.4.2'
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
# La cause en dernière ligne, sans la pile de PowerShell : c'est ce que l'interface affiche.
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
$E = if ($Ide) { @{ Label = 'Copilot dans l''IDE' } } else { $Engines[$Engine] }
Write-Host "Moteur : $($E.Label)   (pour en changer : -Engine copilot|claude|codex|gemini|ide)"

# ---------------------------------------------------------------- proxy
if ($Proxy) {
    $vars = [ordered]@{ HTTP_PROXY = $null; HTTPS_PROXY = $null; NO_PROXY = $null }
    if ($Proxy -ne 'none') {
        if ($Proxy -notmatch '://') { $Proxy = "http://$Proxy" }
        $uri = $null
        if (-not [Uri]::TryCreate($Proxy, 'Absolute', [ref]$uri) -or $uri.Scheme -notin 'http', 'https' -or -not $uri.Host) { throw 'Proxy illisible. Forme attendue : http://hote:port' }
        $vars.HTTP_PROXY = $vars.HTTPS_PROXY = $Proxy
        # L'interface tourne en local : elle ne doit jamais passer par le proxy.
        $vars.NO_PROXY = (@('localhost', '127.0.0.1') + @("$NoProxy" -split '[,;\s]+' | Where-Object { $_ }) | Select-Object -Unique) -join ','
    }
    foreach ($v in $vars.Keys) {
        [Environment]::SetEnvironmentVariable($v, $vars[$v], 'Process')
        if (-not $CheckOnly) { [Environment]::SetEnvironmentVariable($v, $vars[$v], 'User') }
    }
    # Sans l'éventuel mot de passe : le journal s'affiche et se partage.
    if ($Proxy -eq 'none') { Ok 'proxy retiré' } else { Ok "proxy $($uri.Host):$($uri.Port), sauf pour $($vars.NO_PROXY)" }
}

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
    elseif (-not $RepoOnly) { Warn "$($t.Cmd) manque, utile pour $($t.Why) : winget install --id $($t.Id) -e" }
}
if ((Has 'git') -and -not (git config user.email)) { Fail 'git n''a pas d''identité : git config --global user.email / user.name'; $blocking++ }

if ($CheckOnly) {
    if ($Ide) { Ok 'aucun CLI d''agent nécessaire' }
    elseif (FindCli $Engine) { Ok $Engine } else { Warn "$Engine sera installé par le script" }
    if (Has 'openspec') { Ok 'openspec' } else { Warn 'openspec sera installé par le script' }
    if ($blocking) { exit 1 } else { exit 0 }
}
if ($blocking) { throw "$blocking prérequis manquant(s). Corrige ou relance avec -InstallMissing." }

# ---------------------------------------------------------------- 2. CLI
Step "2. $($E.Label) et OpenSpec"
$npmHelp = 'npm a échoué. Sur un poste d''entreprise, vérifie le registre (npm config get registry) et le proxy.'
if ($Ide) { Ok 'aucun CLI à installer : l''agent est le chat de l''IDE' }
else {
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
}
$current = if (Has 'openspec') { "$(openspec --version)".Trim() } else { '' }
if ($current -eq $OpenSpecVersion) { Ok "openspec $current" }
else {
    npm install -g "@fission-ai/openspec@$OpenSpecVersion" --no-fund --no-audit
    if ($LASTEXITCODE -ne 0) { throw $npmHelp }
    RefreshPath; Ok "openspec $OpenSpecVersion"
}

# ---------------------------------------------------------------- 3. le point bloquant
if ($Ide) {
    Step '3. Outil de contrôle appelé par le chat'
    $bin = Join-Path $FactoryHome 'bin'
    # Une sortie séparée : l'interface ouverte verrouille la sienne.
    $output = Join-Path $FactoryHome 'build'
    if ($RepoOnly -and (Test-Path (Join-Path $bin 'DarkFactory.dll'))) { Ok 'déjà installé' }
    else {
    Native 'La compilation' { dotnet build (Join-Path $PSScriptRoot 'src') -c Release -o $output -v quiet --nologo | Out-Null }
    New-Item -ItemType Directory -Force $bin | Out-Null
    Copy-Item (Join-Path $output '*') $bin -Recurse -Force
    Ok "commande factory installée : $bin"
    }
}
elseif ($SkipAgentTest) { Step '3. Test de l''agent'; Warn 'test sauté' }
else {
    Step "3. $($E.Label) répond-il sans interface ?"
    $probe = $E.Test
    # Hors de tout repo : le test ne doit charger ni skills ni configuration de projet.
    New-Item -ItemType Directory -Force $FactoryHome | Out-Null
    Push-Location $FactoryHome
    # Windows PowerShell transforme la moindre ligne de stderr en erreur fatale quand la préférence est Stop.
    $ErrorActionPreference = 'Continue'
    try { $answer = $null | & $cli @probe 2>&1 | ForEach-Object { "$_" } | Out-String; $code = $LASTEXITCODE }
    finally { $ErrorActionPreference = 'Stop'; Pop-Location }
    if ($code -eq 0 -and $answer -cmatch '\bOK\b') { Ok 'mode non interactif opérationnel' }
    else {
        Fail "$($E.Label) ne répond pas. Sa réponse :"
        Write-Host ($answer.Trim() -replace '(?m)^', '        ')
        if ($Engine -eq 'copilot' -and $answer -match 'policy') {
            Write-Host '      Ton organisation n''autorise pas Copilot CLI. Deux solutions :'
            Write-Host '        1. demander à l''admin GitHub d''activer la policy « Copilot CLI »'
            Write-Host '        2. si Copilot est autorisé dans ton IDE, choisir « Copilot dans l''IDE » (-Engine ide)'
            exit 1
        }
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
if ($New -and -not $RepoPath) { throw '-New demande -RepoPath : le dossier du projet à créer.' }
if (-not $Demo -and -not $RepoPath) {
    Step 'Poste prêt.'
    Write-Host '  Équipe maintenant un repo : .\setup.ps1 -Demo   ou   .\setup.ps1 -RepoPath <dossier>'
    exit 0
}
New-Item -ItemType Directory -Force $FactoryHome, (Join-Path $FactoryHome 'holdouts') | Out-Null
if ($Demo) {
    if (-not $RepoPath) { $RepoPath = Join-Path $HOME 'dark-factory-demo' }
    Step "4. Repo de démo : $RepoPath"
    # Un dossier de démo sans aucun commit vient d'une installation interrompue : on la reprend.
    $resume = (Test-Path (Join-Path $RepoPath '.git')) -and (Test-Path (Join-Path $RepoPath 'TICKET.md')) -and -not (git -C $RepoPath rev-list -n 1 --all)
    if ($resume) { Ok 'installation interrompue, reprise' }
    elseif (Test-Path $RepoPath) { throw "$RepoPath existe déjà. Supprime-le ou passe -RepoPath." }
    else {
        Copy-Item (Join-Path $PSScriptRoot 'demo') $RepoPath -Recurse
        Move-Item (Join-Path $RepoPath 'gitignore.txt') (Join-Path $RepoPath '.gitignore')
        Copy-Item (Join-Path $PSScriptRoot 'demo-holdout/demo.json') (Join-Path $FactoryHome 'holdouts/demo.json') -Force
        Native 'git init' { git -C $RepoPath init -q -b main }
    }
}
elseif ($New) {
    Step "4. Nouveau projet : $RepoPath"
    $name = (Split-Path $RepoPath -Leaf) -replace '[^A-Za-z0-9_.]', '_' -replace '^(?=\d)', '_'
    # L'outil du langage, vérifié avant de créer quoi que ce soit.
    $need = @{ python = 'python'; java = 'mvn'; go = 'go'; rust = 'cargo' }[$Template]
    if ($need -and -not (Has $need)) { throw "$need est introuvable sur ce poste. Installe-le, puis relance." }
    if ($Template -eq 'other' -and -not $Test) { throw 'Donne la commande de tests : l''usine s''en sert pour juger le code.' }
    # La marque dit que ce dossier est à nous : une installation interrompue est reprise, le dossier d'un autre jamais touché.
    $mark = Join-Path $RepoPath '.git/dark-factory-new'
    $resume = (Test-Path $mark) -and -not (git -C $RepoPath rev-list -n 1 --all)
    if ($resume) { Ok 'installation interrompue, reprise' }
    elseif (Test-Path $RepoPath) { throw "$RepoPath existe déjà. Supprime-le ou choisis un autre dossier." }
    else { New-Item -ItemType Directory $RepoPath | Out-Null }
    Push-Location $RepoPath
    try {
        Native 'git init' { git init -q -b main }
        WriteUtf8 $mark ''
        $root = (Get-Location).ProviderPath
        function Put($file, $text) { $f = Join-Path $root $file; New-Item -ItemType Directory -Force (Split-Path $f) | Out-Null; WriteUtf8 $f ($text -replace "`r`n", "`n") }
        $pkg = $name.ToLowerInvariant() -replace '[^a-z0-9]+', '_' -replace '^_+|_+$', ''
        # Chaque squelette est minimal : de quoi compiler et passer un premier test. Le reste est le travail du ticket.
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
                Native 'dotnet new' { dotnet new $Template -n $name -o "src/$name" --no-restore --force | Out-Null }
                Native 'dotnet new' { dotnet new xunit -n "$name.Tests" -o "tests/$name.Tests" --no-restore --force | Out-Null }
                Native 'dotnet add' { dotnet add $tests reference $lib | Out-Null }
                # Écrite ici, sans « dotnet sln add » : depuis le SDK 11, dotnet new ajoute déjà le projet à la solution et l'ajout échoue.
                Put "$name.slnx" "<Solution>`n  <Folder Name=`"/src/`">`n    <Project Path=`"$lib`" />`n  </Folder>`n  <Folder Name=`"/tests/`">`n    <Project Path=`"$tests`" />`n  </Folder>`n</Solution>`n"
            }
        }
    }
    finally { Pop-Location }
    Ok "projet $name ($Template)"
}
else { Step "4. Repo : $RepoPath" }

$RepoPath = (Resolve-Path $RepoPath).Path
if (-not (Test-Path (Join-Path $RepoPath '.git'))) { throw "$RepoPath n'est pas la racine d'un repo git." }
Push-Location $RepoPath
try {
    if (-not $Demo -and -not $New -and (git status --porcelain)) { throw 'Le repo a des modifications en cours. Commite ou remise-les avant.' }

    # Avant de toucher au repo : sans commande de build ou de tests, l'usine n'a aucun moyen de juger le code.
    $sensors = @()
    if (-not (Test-Path 'factory.json')) {
        $files = @(git ls-files --cached --others --exclude-standard)
        # Le fichier le plus proche de la racine : c'est lui qui pilote le reste.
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
        elseif (Test-Path 'go.mod') { $sensors = @(@('build', 'go build ./...'), @('tests', 'go test ./...')) }
        elseif (Test-Path 'pom.xml') { $sensors += , @('tests', "$(Wrapper 'mvnw' 'mvn') -q -B verify") }
        elseif ((Test-Path 'build.gradle') -or (Test-Path 'build.gradle.kts')) { $sensors += , @('tests', "$(Wrapper 'gradlew' 'gradle') build --console=plain") }
        elseif (First '\.py$') {
            $config = 'pyproject.toml', 'setup.cfg', 'tox.ini', 'pytest.ini', 'requirements.txt', 'requirements-dev.txt' | Where-Object { Test-Path $_ }
            $pytest = (Test-Path 'pytest.ini') -or (First '(^|/)conftest\.py$') -or ($config -and (Select-String -Path $config -Pattern 'pytest' -Quiet))
            if ($pytest) { $sensors += , @('tests', 'python -m pytest -q') }
            elseif (First '(^|/)test[^/]*\.py$') { $sensors += , @('tests', 'python -m unittest') }
        }
        if (-not $sensors) { throw 'Je n''ai pas reconnu comment compiler et tester ce logiciel. Donne ses commandes de build et de tests.' }
    }

    if (Test-Path 'openspec/config.yaml') { Ok 'OpenSpec déjà initialisé' }
    else {
        # Les skills vont dans .agents/skills, lu par les quatre moteurs : le repo ne dépend pas du choix de chacun.
        Native 'openspec init' { openspec init --tools 'github-copilot,claude,codex,gemini' --scope project --no-copilot-cloud --no-animation --force | Out-Null }
        Ok 'OpenSpec initialisé'
    }

    if ($Ide) {
        # Seuls les fichiers de l'usine sont posés : le reste de .github n'est pas touché.
        Copy-Item (Join-Path $PSScriptRoot 'ide/*') $RepoPath -Recurse -Force
        if ($env:OS -ne 'Windows_NT') { Copy-Item (Join-Path $PSScriptRoot 'ide/.github'), (Join-Path $PSScriptRoot 'ide/.dark-factory') $RepoPath -Recurse -Force }
        Ok 'agents, hooks et commande posés dans .github et .dark-factory'
    }

    if ($SkipBmad) { Warn 'BMAD sauté' }
    elseif (Test-Path '.agents/skills/bmad') { Ok 'BMAD déjà installé' }
    else {
        # Copie embarquée dans bmad/ : l'installeur officiel clone github.com, ce que beaucoup de réseaux d'entreprise bloquent.
        New-Item -ItemType Directory -Force '.agents/skills' | Out-Null
        Copy-Item (Join-Path $PSScriptRoot 'bmad/skills/*') '.agents/skills' -Recurse -Force
        Copy-Item (Join-Path $PSScriptRoot 'bmad/LICENSE') '.agents/LICENSE-bmad'
        if (-not (Test-Path 'skills-lock.json')) { Copy-Item (Join-Path $PSScriptRoot 'bmad/skills-lock.json') . }
        Ok 'BMAD installé'
    }

    if ($SkipEgm) { Warn 'EGM sauté' }
    elseif (Test-Path '.agents/skills/egm') { Ok 'EGM déjà installé' }
    else {
        # Ses skills lisent ../../resources et ../../agents : .agents est leur racine, les fichiers restent ceux de Google.
        New-Item -ItemType Directory -Force '.agents' | Out-Null
        Copy-Item (Join-Path $PSScriptRoot 'egm/agents-root/*') '.agents' -Recurse -Force
        Copy-Item (Join-Path $PSScriptRoot 'egm/LICENSE') '.agents/LICENSE-egm'
        Ok 'EGM installé (/egm dans le chat)'
    }

    if (Test-Path 'factory.json') { Ok 'factory.json présent' }
    else {
        $lines = ($sensors | ForEach-Object { "    { `"name`": `"$($_[0])`", `"command`": $(ConvertTo-Json $_[1] -Compress) }" }) -join ",`n"
        # Ce que l'agent peut lancer lui-même : les outils des capteurs, rien d'autre.
        $allow = (@('write') + @($sensors | ForEach-Object { "shell($(($_[1] -split '\s+')[0]):*)" }) + 'shell(openspec:*)' | Select-Object -Unique | ForEach-Object { ConvertTo-Json $_ -Compress }) -join ', '
        WriteUtf8 (Join-Path $RepoPath 'factory.json') @"
{
  // Chaque capteur doit être rapide, déterministe et VERT avant de lancer un ticket.
  "sensors": [
$lines
  ],
  // Golden master hors du repo. Décommente quand tu as capturé des cas entrée/sortie :
  // "holdout": { "command": "commande-du-logiciel {args}", "cases": "~/.dark-factory/holdouts/monapp.json" },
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
        Ok 'factory.json créé, relis les commandes des capteurs'
    }

    if ($Demo -or $New -or $Commit) {
        Native 'git add' { git -c core.safecrlf=false add -A }
        git diff --cached --quiet
        if ($LASTEXITCODE -ne 0) { Native 'git commit' { git commit -q -m 'chore: mise en place de Dark Factory' }; Ok 'repo commité, rien n''est poussé' }
    }
}
finally { Pop-Location }

$repos = Join-Path $FactoryHome 'repos.txt'
$known = @($RepoPath) + @(if (Test-Path $repos) { Get-Content $repos -Encoding UTF8 }) | Select-Object -Unique
WriteUtf8 $repos (($known -join "`n") + "`n")

Step 'Terminé.'
if (-not $Demo -and -not $New -and -not $Commit) { Write-Host '  Relis puis commite factory.json, openspec/, .agents/, skills-lock.json, et .github/ et .dark-factory/ s''ils ont été ajoutés : l''usine part du dernier commit.' }
if ($Ide) {
    Write-Host "  1. Ouvre $RepoPath dans VS Code (accepte de faire confiance au dossier) ou Visual Studio 2026."
    Write-Host '  2. Dans le chat Copilot, choisis l''agent « Dark Factory » et écris ton ticket.'
}
else { Write-Host '  Lance ensuite : .\start.ps1' }
