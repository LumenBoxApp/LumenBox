<#
    Publishes the website (the docs folder of main) to the LumenBoxApp/lumenboxapp.github.io repository,
    which GitHub Pages serves at https://lumenboxapp.github.io/.
    Run it after pushing a change in docs. The site repository holds only the history of docs (git subtree).
#>
param([string]$Branch = 'main')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    $sha = git subtree split --prefix docs $Branch
    if ($LASTEXITCODE -ne 0 -or -not $sha) { throw 'git subtree split failed.' }
    git push https://github.com/LumenBoxApp/lumenboxapp.github.io.git "$($sha.Trim()):refs/heads/main" --force
    if ($LASTEXITCODE -ne 0) { throw 'Push to the site repository failed.' }
    "Site published from $($sha.Trim())."
} finally { Pop-Location }
