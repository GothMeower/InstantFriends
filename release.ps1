# Builds Instant Friends, publishes the zip as a GitHub release and updates repo.json, the file
# Dalamud reads from: https://raw.githubusercontent.com/GothMeower/InstantFriends/main/repo.json
#
# 1. Raise <Version> in InstantFriends/InstantFriends.csproj.
# 2. Run: .\release.ps1 "What changed"
# Needs the GitHub CLI signed in (gh auth login) and a clean working tree.

param([string]$Notes = "")

# Not "Stop": Windows PowerShell turns git's warnings on stderr into errors. Exit codes are checked instead.
$ErrorActionPreference = "Continue"
function Assert-Ok([string]$what) { if ($LASTEXITCODE -ne 0) { throw "$what failed." } }
Set-Location $PSScriptRoot
$gh = (Get-Command gh -ErrorAction SilentlyContinue).Source
if (-not $gh) { $gh = "C:\Program Files\GitHub CLI\gh.exe" }
$repo = "GothMeower/InstantFriends"

if (git status --porcelain) { throw "Commit or stash your changes first." }

dotnet build -c Release InstantFriends/InstantFriends.csproj
if ($LASTEXITCODE -ne 0) { throw "Build failed." }

$manifest = Get-Content InstantFriends/bin/Release/InstantFriends/InstantFriends.json -Raw | ConvertFrom-Json
$version = $manifest.AssemblyVersion
$tag = "v$version"
if (git tag --list $tag) { throw "$tag already exists. Raise <Version> in InstantFriends.csproj." }

$zip = "https://github.com/$repo/releases/download/$tag/latest.zip"
$entry = [ordered]@{
    Author              = $manifest.Author
    Name                = $manifest.Name
    InternalName        = $manifest.InternalName
    AssemblyVersion     = $version
    Punchline           = $manifest.Punchline
    Description         = $manifest.Description
    Changelog           = $Notes
    Tags                = $manifest.Tags
    ApplicableVersion   = $manifest.ApplicableVersion
    DalamudApiLevel     = $manifest.DalamudApiLevel
    RepoUrl             = $manifest.RepoUrl
    IconUrl             = $manifest.IconUrl
    IsHide              = $false
    IsTestingExclusive  = $false
    LoadRequiredState   = $manifest.LoadRequiredState
    LoadSync            = $manifest.LoadSync
    LoadPriority        = $manifest.LoadPriority
    AcceptsFeedback     = $false
    LastUpdate          = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    DownloadLinkInstall = $zip
    DownloadLinkUpdate  = $zip
    DownloadLinkTesting = $zip
}
# Dalamud expects a JSON array, even with one plugin.
# WriteAllText writes UTF-8 without a BOM on both Windows PowerShell and PowerShell 7.
[IO.File]::WriteAllText("$PSScriptRoot\repo.json", "[`n" + ($entry | ConvertTo-Json -Depth 4) + "`n]")

git add repo.json; Assert-Ok "git add"
git commit -q -m "Release $tag"; Assert-Ok "git commit"
git tag $tag; Assert-Ok "git tag"
git push origin HEAD --tags; Assert-Ok "git push"

& $gh release create $tag InstantFriends/bin/Release/InstantFriends/latest.zip --repo $repo --title "Instant Friends $version" --notes $(if ($Notes) { $Notes } else { "Instant Friends $version" })
if ($LASTEXITCODE -ne 0) { throw "Creating the release failed." }

Write-Host "Released $tag. Dalamud repo link: https://raw.githubusercontent.com/$repo/main/repo.json"
