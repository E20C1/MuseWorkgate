#Requires -Version 7.2
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
Push-Location (Split-Path $PSScriptRoot -Parent)
try {
    $sdk = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\*\x64\makeappx.exe" |
        Sort-Object { [version]$_.Directory.Parent.Name } -Descending | Select-Object -First 1
    if (!$sdk) { throw 'Windows SDK の MakeAppx が必要です。' }
    $root = Join-Path $PWD ('.artifacts/' + [guid]::NewGuid().ToString('N'))
    $app = Join-Path $root 'app'
    $package = Join-Path $root 'MuseWorkgate-preview-unsigned.msix'
    $expanded = Join-Path $root 'expanded'
    dotnet restore MuseWorkgate.slnx --locked-mode --disable-build-servers
    if ($LASTEXITCODE) { throw '復元に失敗しました。' }
    dotnet publish Desktop/Desktop.csproj -c Release -r win-x64 --self-contained true --no-restore --disable-build-servers -o $app
    if ($LASTEXITCODE) { throw '発行に失敗しました。' }
    Copy-Item packaging/AppxManifest.xml, LICENSE, packaging/BouncyCastle.LICENSE.txt, THIRD_PARTY_NOTICES.md -Destination $app
    Copy-Item packaging/Assets -Destination $app -Recurse
    $assets = Get-Content Desktop/obj/project.assets.json -Raw | ConvertFrom-Json -AsHashtable
    $deps = Get-Content "$app/MuseWorkgate.deps.json" -Raw | ConvertFrom-Json -AsHashtable
    foreach ($name in 'microsoft.netcore.app','microsoft.windowsdesktop.app','microsoft.aspnetcore.app') {
        $runtime = "$name.runtime.win-x64"
        $entries = @($deps.libraries.Keys | Where-Object { $_ -like "runtimepack.$runtime/*" })
        if ($entries.Count -ne 1) { throw "ランタイムの版を特定できません $name" }
        $version = [version]$entries[0].Split('/')[1]
        $found = $false
        foreach ($folder in $assets.packageFolders.Keys) {
            $source = Join-Path $folder "$runtime/$version"
            if (!(Test-Path "$source/LICENSE.TXT") -and !(Test-Path "$source/LICENSE")) { continue }
            foreach ($file in 'LICENSE','LICENSE.TXT','THIRD-PARTY-NOTICES.TXT') {
                if (Test-Path "$source/$file") { Copy-Item "$source/$file" "$app/$name-$($file.Split('.')[0]).txt" }
            }
            $found = $true
            break
        }
        if (!$found) { throw "同梱ランタイムの表記がありません $name" }
    }
    $files = Get-ChildItem $app -File -Recurse
    if ($files | Where-Object { ($_.Extension -eq '' -and $_.Name -notlike '*LICENSE') -or $_.Extension -notin '','.dll','.exe','.json','.txt','.md','.xml','.png','.dat' -or
        ($_.Extension -eq '.exe' -and $_.Name -notin 'MuseWorkgate.exe','createdump.exe') -or
        $_.Name -match 'JobRunner|watchdog|appsettings|^workgate\.json$' }) { throw '配布候補に対象外ファイルがあります。' }
    & $sdk.FullName pack /d $app /p $package 2>&1 | Select-Object -Last 5
    if ($LASTEXITCODE) { throw 'MSIXの作成に失敗しました。' }
    & $sdk.FullName unpack /p $package /d $expanded | Select-Object -Last 3
    if ($LASTEXITCODE) { throw '展開できません。' }
    foreach ($file in $files) {
        $relative = [IO.Path]::GetRelativePath($app,$file.FullName)
        if ((Get-FileHash $file.FullName).Hash -ne (Get-FileHash (Join-Path $expanded $relative)).Hash) {
            throw "展開後の内容が不一致です $relative"
        }
    }
    Write-Output "検証用の未署名MSIX  $package  ($($files.Count) files)"
} finally { Pop-Location }
