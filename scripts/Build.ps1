param([switch]$Publish, [string]$DotNet, [string]$PublishDirectory)
$ErrorActionPreference = 'Stop'
Push-Location (Split-Path $PSScriptRoot -Parent)
try {
    if (!$DotNet) { $local=Join-Path (Get-Location) '.tools/dotnet/dotnet.exe'; $DotNet=if(Test-Path $local){$local}else{'dotnet'} }
    $env:DOTNET_CLI_HOME=Join-Path (Get-Location) '.cache/dotnet-home'
    $env:NUGET_PACKAGES=Join-Path (Get-Location) '.cache/nuget'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
    $env:DOTNET_GENERATE_ASPNET_CERTIFICATE='false'
    $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH='false'
    $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE='1'
    if ($Publish) {
        $gitRoot=& git rev-parse --show-toplevel
        if ($LASTEXITCODE -or [IO.Path]::GetFullPath($gitRoot) -ne [IO.Path]::GetFullPath((Get-Location).Path)) {
            throw '正式发布必须从本项目 Git 冻结提交构建。'
        }
        if (@(& git status --porcelain).Count) { throw '正式发布要求工作区干净；请先审查并提交源码。' }
        $sourceCommit=& git rev-parse HEAD
        $version=([xml](Get-Content Directory.Build.props -Raw)).Project.PropertyGroup.Version
        $evidence=Join-Path artifacts "v$version"
        if (Test-Path "$evidence/release-provenance.json") { throw '该版本已有构建记录，请保留原件。' }
        $freeze=@{ProductionFiles=@(git ls-files src Directory.Build.props | ForEach-Object {
            [pscustomobject]@{File=$_; SHA256=(Get-FileHash -LiteralPath $_).Hash}
        })}
        if (!$freeze.ProductionFiles.Count) { throw '缺少生产文件清单。' }
        foreach ($file in $freeze.ProductionFiles) {
            if ((Get-FileHash -LiteralPath $file.File -Algorithm SHA256).Hash -ne $file.SHA256) {
                throw "冻结生产源码已变化：$($file.File)"
            }
        }
    }
    & $DotNet restore DataDrift.sln --disable-parallel -m:1
    if ($LASTEXITCODE -ne 0) { throw '正式还原失败。' }
    & $DotNet build DataDrift.sln -c Release --no-restore -m:1
    if ($LASTEXITCODE -ne 0) { throw '正式构建失败；不会继续测试或发布。' }
    $env:DATADRIFT_TEST_PARENT=Join-Path (Get-Location) 'artifacts'
    New-Item -ItemType Directory -Force $env:DATADRIFT_TEST_PARENT | Out-Null
    & $DotNet run --project tests/DataDrift.Tests -c Release --no-build | Tee-Object -Variable testOutput
    if ($LASTEXITCODE -ne 0) { throw '核心风险测试失败；不会继续发布。' }
    if ($Publish) {
        if (($testOutput -join "`n") -notmatch 'SUMMARY PASS=\d+ FAIL=0 SKIP=\d+') { throw '缺少正式测试汇总，不自动发布。' }
        # Native symbolic-link creation requires a privilege unavailable on some ordinary accounts.
        # It is an explicitly reported compatibility limitation, not a passed test.
        $blocked=@($testOutput | Where-Object {
            $_ -match '^SKIP ' -and $_ -notmatch '^SKIP native (symbolic link|case-sensitive directory) setup:'
        })
        if ($blocked.Count) { throw '核心验证存在未解释的跳过，不自动发布。' }
        if (!$PublishDirectory) { $PublishDirectory=Join-Path 'artifacts' ('portable-win-x64-'+(Get-Date -Format 'yyyyMMdd-HHmmss')) }
        if(Test-Path $PublishDirectory) { throw '发行目录已存在，请指定全新目录。' }
        & $DotNet publish src/DataDrift.App -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -p:PublishTrimmed=false `
            -p:ContinuousIntegrationBuild=true -p:EnableSourceLink=false -p:EnableSourceControlManagerQueries=false `
            "-p:PathMap=$pwd=/_/" -p:DebugType=None -p:DebugSymbols=false -o $PublishDirectory -m:1
        if ($LASTEXITCODE -ne 0) { throw '发布失败。' }
        if ((git rev-parse HEAD) -ne $sourceCommit -or @(git status --porcelain).Count) { throw '构建过程中源码发生变化。' }
        $releaseRoot=[IO.Path]::GetFullPath($PublishDirectory)
        # Publish does not copy runtime-pack legal notices automatically.
        Copy-Item -LiteralPath (Join-Path (Get-Location) 'licenses') -Destination (Join-Path $releaseRoot 'licenses') -Recurse
        Get-ChildItem -LiteralPath $releaseRoot -Recurse -File | ForEach-Object { [pscustomobject]@{Path=[IO.Path]::GetRelativePath($releaseRoot,$_.FullName);SHA256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash} } | Export-Csv -LiteralPath ($releaseRoot+'-sha256.csv')
        if (Get-ChildItem -LiteralPath $releaseRoot -Recurse -Filter '*.pdb') { throw '发行目录中仍有调试文件。' }
        $provenance=[pscustomobject]@{
            SourceCommit=$sourceCommit
            ObservedAt=[DateTimeOffset]::Now.ToString('O')
            SDK=(& $DotNet --version)
            Configuration='Release; win-x64; self-contained; ContinuousIntegrationBuild=true'
            ProductionFiles=$freeze.ProductionFiles
            ReleaseAssemblies=@('DataDrift.exe','DataDrift.dll','DataDrift.Core.dll','DataDrift.Windows.dll') | ForEach-Object {
                [pscustomobject]@{File=$_;SHA256=(Get-FileHash -LiteralPath (Join-Path $releaseRoot $_) -Algorithm SHA256).Hash}
            }
            SourceLinkEnabled=$false
        }
        New-Item -ItemType Directory -Force $evidence | Out-Null
        $provenance | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath "$evidence/release-provenance.json"
        Write-Output '发布仅生成产物，仍须实际启动并完成 GUI 验收；不自动宣称交付完成。'
    }
} finally { Pop-Location }
