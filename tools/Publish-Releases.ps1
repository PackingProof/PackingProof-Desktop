# 把当前 tag 的桌面端产物发布到 GitHub 与 Gitee Release。
#
#   pwsh -NoProfile -File tools\Publish-Releases.ps1 [-NotesFile <release-notes-file>] `
#       [-Title "<一句话内容>"] [-Prerelease] [-ConfirmCommitCoverage] `
#       [-UpdateNotes] [-ReplaceAssets] [-ValidateOnly]
#
# 约定（与 docs/development/RELEASE_AND_RUNTIME.md 的资产表一致）：
# - GitHub：Setup、update JSON、可选 AppPatch；仅新启动器基线时附 LauncherPatch
# - Gitee：update JSON、可选 AppPatch；完整 Setup 小于 100MB 时直接上传 Setup，
#   否则上传商店桥接安装器（-StoreBridgeInstallerPath），不再生成 no-runtime；仅新启动器基线时附 LauncherPatch
# - 完整 7z 与完整 ZIP 是本地产物，任何渠道都不上传
# - 产物必须已由 tools\Publish-CleanPackage.ps1 生成并通过校验
# - 标题固定 `v<X.Y.Z> <一句话内容>`，两个平台保持一致
# - 发布笔记默认取 package 产物目录里的 RELEASE_NOTES_v<X.Y.Z>.md，且必须覆盖
#   release_commits_v<X.Y.Z>.txt 里的全部提交；确认后加 -ConfirmCommitCoverage
# - 已经发布过的版本要只更新正文时，用 -UpdateNotes 重跑
# - 已经发布过的版本要换附件（例如补写更新清单里的启动器摘要）时加 -ReplaceAssets；
#   Gitee 会先删掉同名附件再上传，不会留重复文件
# - GitHub 用 gh、Gitee 用 gitee CLI；Gitee 令牌固定取 .env 的 GITEE_TOKEN
#   注入环境变量后交给 CLI，脚本不打印也不落盘凭据
# - 正式发布还必须校验同一版本的 Microsoft Store MSIX；它提交 Partner Center，
#   不上传 GitHub/Gitee Release

param(
    [Parameter(Position = 0)]
    [string]$NotesFile = "",
    [string]$Tag = "",
    [string]$Title = "",
    [switch]$Prerelease,
    [switch]$ConfirmCommitCoverage,
    [switch]$UpdateNotes,
    [switch]$ReplaceAssets,
    [switch]$ValidateOnly,
    [string]$StoreBridgeInstallerPath = ""
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
Set-Location $repoRoot

. (Join-Path $PSScriptRoot "Branding.Common.ps1")
$brand = Get-BrandProfile -RepoRoot $repoRoot
if ($brand.ExtensionMarketPublicKeyIsPlaceholder) {
    throw "当前软件配置仍使用扩展市场公钥占位值，不能创建 Release"
}
$repoSlug = $brand.RepositorySlug

. (Join-Path $PSScriptRoot "GiteeAuth.Common.ps1")
. (Join-Path $PSScriptRoot "ReleaseAuth.Common.ps1")
. (Join-Path $PSScriptRoot "ReleaseVersion.Common.ps1")
. (Join-Path $PSScriptRoot "ReleaseNotes.Common.ps1")

function Assert-Command {
    param([string]$Name, [string]$Hint)

    if (-not (Get-Command $Name -ErrorAction SilentlyContinue)) {
        throw "找不到 $Name，$Hint"
    }
}

function Test-IsInsidePackageDir {
    param([string]$Path, [string]$RepoRoot)

    $packageRoot = [System.IO.Path]::GetFullPath((Join-Path $RepoRoot "package"))
    return $Path.StartsWith(($packageRoot.TrimEnd('\') + '\'), [System.StringComparison]::OrdinalIgnoreCase)
}

function Get-LocalFileSha256 {
    param([Parameter(Mandatory = $true)][string]$Path)

    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}

# 只挑内容真的变了的附件：GitHub 附件带 sha256 可以直接比对，
# Gitee 附件只有大小，用大小判断（更新清单这类文本文件大小一定会变）。
function Get-StaleGitHubAssets {
    param(
        [Parameter(Mandatory = $true)][string]$Repository,
        [Parameter(Mandatory = $true)][string]$Tag,
        [Parameter(Mandatory = $true)][string[]]$Assets
    )

    $assetsJson = & gh release view $Tag --repo $Repository --json assets
    if ($LASTEXITCODE -ne 0) {
        throw "读取 GitHub Release 附件失败"
    }

    $uploadedHashes = @{}
    foreach ($asset in @((($assetsJson | ConvertFrom-Json).assets))) {
        $digest = "$($asset.digest)"
        $uploadedHashes["$($asset.name)"] = if ($digest.StartsWith("sha256:", [System.StringComparison]::OrdinalIgnoreCase)) {
            $digest.Substring(7).ToLowerInvariant()
        }
        else {
            ""
        }
    }

    $stale = @()
    foreach ($asset in $Assets) {
        $name = Split-Path -Leaf $asset
        if ($uploadedHashes.ContainsKey($name) -and
            $uploadedHashes[$name] -eq (Get-LocalFileSha256 -Path $asset)) {
            continue
        }
        $stale += $asset
    }
    return $stale
}

function Get-StaleGiteeAssets {
    param(
        [Parameter(Mandatory = $true)][string]$Repository,
        [Parameter(Mandatory = $true)][long]$ReleaseId,
        [Parameter(Mandatory = $true)][string[]]$Assets
    )

    $uploadedSizes = @{}
    $attachments = @(Get-GiteeReleaseAttachments -Repository $Repository -ReleaseId $ReleaseId)
    foreach ($attachment in $attachments) {
        $uploadedSizes["$($attachment.name)"] = [long]$attachment.size
    }

    $stale = @()
    foreach ($asset in $Assets) {
        $name = Split-Path -Leaf $asset
        $size = (Get-Item -LiteralPath $asset).Length
        if ($uploadedSizes.ContainsKey($name) -and $uploadedSizes[$name] -eq $size) {
            continue
        }
        $stale += $asset
    }
    return $stale
}

if (git status --porcelain --untracked-files=all) {
    throw "发布前 Git 工作区必须干净"
}

# 正常发布时 tag 就在当前提交上；补写已发布版本的正文时 HEAD 会领先于 tag，
# 这种情况显式传 -Tag <tag>（脚本会再校验 tag 是否真实存在）。
if (-not [string]::IsNullOrWhiteSpace($Tag)) {
    $tag = $Tag.Trim()
    & git rev-parse --verify --quiet "$tag^{commit}" 2>$null | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "找不到 tag：$tag"
    }
}
else {
    # 发行标签与启动器标签（launcher-vX.Y.Z）可能同时落在 HEAD 上 —— 重建启动器基线时就是这样。
    # 不能再用 git describe --tags --exact-match：它会挑到 launcher-vX.Y.Z，于是版本与产物名全算错。
    # 与 Publish-CleanPackage.ps1 同一口径：只在 HEAD 上的标签里认 v<数字> 形式的发行标签。
    $tag = @(& git tag --points-at HEAD 2>$null) |
        Where-Object { $_ -match '^v\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?$' } |
        Select-Object -First 1
    if ([string]::IsNullOrWhiteSpace($tag)) {
        # 兜底：没有 v 形式标签在 HEAD 上时，再看有没有精确匹配的版本标签
        $tag = (git describe --tags --match "v[0-9]*" --exact-match 2>$null)
    }
    if ([string]::IsNullOrWhiteSpace($tag)) {
        throw "当前提交没有 v<X.Y.Z> 标签：请先建发行标签，或为已发布版本补正文时显式传 -Tag <tag>"
    }
    $tag = $tag.Trim()
}

$headCommit = (git rev-parse HEAD).Trim()
$tagCommit = (git rev-parse "$tag^{commit}").Trim()
$tagMatchesHead = [string]::Equals($headCommit, $tagCommit, [System.StringComparison]::OrdinalIgnoreCase)
if (-not $tagMatchesHead -and -not ($UpdateNotes -or $ValidateOnly)) {
    throw "当前提交不是 $tag 指向的提交：正式发布请切到该 tag 再执行；只补正文用 -UpdateNotes，只校验用 -ValidateOnly"
}

# 产物名由 tools\Publish-CleanPackage.ps1 按归一化版本生成：目录与补丁包带 v<纯版本号>，
# Setup 与更新清单用不带 v 的纯版本号。这里必须走同一套归一化，不能拿 tag 直接拼：
# tag 少写 v（0.0.67）或带后缀（v0.0.67-rc1）时，产物名仍然是 v0.0.67，按原 tag 找必然落空。
$artifactNames = Get-ReleaseArtifactNames -Tag $tag -RepoRoot $repoRoot
$version = $artifactNames.NormalizedVersion
$releaseTag = $artifactNames.ReleaseTag
$packageRoot = $artifactNames.PackageRoot
if (-not (Test-Path -LiteralPath $packageRoot)) {
    $candidates = @(Get-ChildItem -Path (Join-Path $repoRoot "package") -Directory -Filter ($brand.ArtifactPrefix + "+*$version*") -ErrorAction SilentlyContinue |
        Select-Object -ExpandProperty Name)
    $hint = if ($candidates.Count -gt 0) { "；package\ 下与 $version 相关的目录有：$($candidates -join '、')" } else { "" }
    throw "找不到产物目录：$packageRoot，请先执行 tools\Publish-CleanPackage.ps1$hint"
}

# 发布笔记不入库，必须来自 package 下该版本自己的产物目录；不传路径时按版本自动推断。
$notesFileName = Get-ReleaseNotesFileName -NormalizedVersion $version
$notesFullPath = if ([string]::IsNullOrWhiteSpace($NotesFile)) {
    Join-Path $packageRoot $notesFileName
}
elseif (Test-Path -LiteralPath $NotesFile -PathType Leaf) {
    (Resolve-Path -LiteralPath $NotesFile).Path
}
else {
    throw "找不到发布笔记：$NotesFile"
}
if (-not (Test-IsInsidePackageDir -Path $notesFullPath -RepoRoot $repoRoot)) {
    throw "发布笔记必须放在 package\ 产物目录下：$notesFullPath"
}
$notesProblems = Get-ReleaseNotesProblems -NotesPath $notesFullPath
if ($notesProblems.Count -gt 0) {
    $details = ($notesProblems | ForEach-Object { "  - $_" }) -join [Environment]::NewLine
    throw "发布笔记校验未通过：$([Environment]::NewLine)$details"
}

# 按资产表挑文件：Setup 与 update JSON 必须存在，补丁包按本次是否生成决定。
$setupPath = Join-Path $packageRoot $artifactNames.SetupFileName
$updateJsonPath = Join-Path $packageRoot $artifactNames.UpdateJsonFileName
$appPatchPath = Join-Path $packageRoot $artifactNames.AppPatchFileName
$launcherPatchPath = Join-Path $packageRoot $artifactNames.LauncherPatchFileName

foreach ($required in @($setupPath, $updateJsonPath)) {
    if (-not (Test-Path -LiteralPath $required)) {
        $existing = @(Get-ChildItem -Path $packageRoot -File -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Name)
        $hint = if ($existing.Count -gt 0) { "；目录内容：$($existing -join '、')" } else { "" }
        throw "缺少必须上传的产物：$required$hint"
    }
}
$setupSize = (Get-Item -LiteralPath $setupPath).Length
$giteeSetupIncluded = Test-GiteeAttachmentFits -Size $setupSize
$giteeBridgeInstallerPath = ""
if (-not $giteeSetupIncluded) {
    $bridgeSource = if (-not [string]::IsNullOrWhiteSpace($StoreBridgeInstallerPath)) {
        [System.IO.Path]::GetFullPath($StoreBridgeInstallerPath)
    } else {
        throw "完整 Setup 达到 100MB，Gitee 需要商店桥接安装器。请传 -StoreBridgeInstallerPath <$($brand.DisplayName) Installer.exe>；不再生成 no-runtime 安装包"
    }
    if (-not (Test-Path -LiteralPath $bridgeSource -PathType Leaf)) {
        throw "商店桥接安装器不存在：$bridgeSource"
    }
    $bridgeName = "$($brand.ArtifactPrefix)_StoreInstaller_$releaseTag.exe"
    $giteeBridgeInstallerPath = Join-Path $packageRoot $bridgeName
    Copy-Item -LiteralPath $bridgeSource -Destination $giteeBridgeInstallerPath -Force
}
$packageIntegrityPath = Join-Path $packageRoot ("package_integrity_" + $releaseTag + ".json")
if (-not (Test-Path -LiteralPath $packageIntegrityPath -PathType Leaf)) {
    throw "缺少 Setup 完整性清单 $($packageIntegrityPath)；请用 tools\Publish-CleanPackage.ps1 重新出包"
}
$packageIntegrity = Get-Content -LiteralPath $packageIntegrityPath -Raw -Encoding UTF8 | ConvertFrom-Json
$payloadAppDir = Resolve-ReleasePayloadAppDir `
    -PackageRoot $packageRoot `
    -Version $version `
    -ExpectedFingerprint ([string]$packageIntegrity.app_payload_sha256)
Assert-SetupPayloadIntegrity `
    -Manifest $packageIntegrity `
    -Version $version `
    -SetupPath $setupPath `
    -AppDir $payloadAppDir
$storeManifestPath = Join-Path $packageRoot $artifactNames.StoreManifestFileName
$storePackagePath = Join-Path $artifactNames.StorePackageRoot $artifactNames.StorePackageFileName
$storeSymbolPath = Join-Path $artifactNames.StorePackageRoot $artifactNames.StoreSymbolFileName
$storeUploadPath = Join-Path $artifactNames.StorePackageRoot $artifactNames.StoreUploadFileName
# 精简 OpenCV 未获 Store 渠道放行时必须用 -SkipStorePackage 出包；
# 当前正式发布仍强制校验同一版本的 Store 包。
$storePackageRequired = -not $UpdateNotes -and -not $Prerelease
$storePackageIncluded = $false
$storeManifest = $null
if (-not (Test-Path -LiteralPath $storeManifestPath -PathType Leaf)) {
    if ($storePackageRequired) {
        throw "正式发布必须包含 Microsoft Store 包：缺少 $($artifactNames.StoreManifestFileName)。请用 tools\Publish-CleanPackage.ps1 重新出包，正式发布不能跳过 Store MSIX。"
    }
}
else {
    $storeManifest = Get-Content -LiteralPath $storeManifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
    $storeUploadExpected = $storePackageRequired -or
        -not [string]::IsNullOrWhiteSpace([string]$storeManifest.upload_file)
    if (-not (Test-Path -LiteralPath $storePackagePath -PathType Leaf)) {
        throw "Store 包清单存在但 MSIX 不存在：$storePackagePath"
    }
    if ($storeUploadExpected -and -not (Test-Path -LiteralPath $storeUploadPath -PathType Leaf)) {
        throw "Store 包清单存在但 msixupload 不存在：$storeUploadPath"
    }
    $symbolPackageExpected = -not $UpdateNotes -or -not [string]::IsNullOrWhiteSpace([string]$storeManifest.symbol_file)
    if ($symbolPackageExpected -and -not (Test-Path -LiteralPath $storeSymbolPath -PathType Leaf)) {
        throw "Store 包清单存在但符号包不存在：$storeSymbolPath"
    }
    $storePackageHash = (Get-FileHash -LiteralPath $storePackagePath -Algorithm SHA256).Hash.ToLowerInvariant()
    $storePackageSize = (Get-Item -LiteralPath $storePackagePath).Length
    if ($symbolPackageExpected) {
        $storeSymbolHash = (Get-FileHash -LiteralPath $storeSymbolPath -Algorithm SHA256).Hash.ToLowerInvariant()
        $storeSymbolSize = (Get-Item -LiteralPath $storeSymbolPath).Length
    }
    if ($storeUploadExpected) {
        $storeUploadHash = (Get-FileHash -LiteralPath $storeUploadPath -Algorithm SHA256).Hash.ToLowerInvariant()
        $storeUploadSize = (Get-Item -LiteralPath $storeUploadPath).Length
    }
    if ([string]$storeManifest.package_file -ne (Split-Path -Leaf $storePackagePath)) {
        throw "Store 包清单文件名与 MSIX 不一致：$($storeManifest.package_file)"
    }
    if ([string]$storeManifest.app_release_version -ne $version) {
        throw "Store 包清单版本与发布版本不一致：$($storeManifest.app_release_version) / $version"
    }
    if ([string]$storeManifest.sha256 -ne $storePackageHash -or
        [long]$storeManifest.size -ne $storePackageSize) {
        throw "Store MSIX 的大小或 SHA256 与清单不一致，拒绝发布"
    }
    if ($symbolPackageExpected) {
        if ([string]$storeManifest.symbol_file -ne (Split-Path -Leaf $storeSymbolPath) -or
            [string]$storeManifest.symbol_sha256 -ne $storeSymbolHash -or
            [long]$storeManifest.symbol_size -ne $storeSymbolSize) {
            throw "Store 符号包的文件名、大小或 SHA256 与清单不一致，拒绝发布"
        }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $storeSymbolArchive = [System.IO.Compression.ZipFile]::OpenRead($storeSymbolPath)
        try {
            $symbolEntries = @($storeSymbolArchive.Entries | Where-Object { $_.Name -like "*.pdb" })
            if ($symbolEntries.Count -eq 0) {
                throw "Store 符号包中没有 PDB 文件，拒绝发布"
            }
        }
        finally {
            $storeSymbolArchive.Dispose()
        }
    }
    if ($storeUploadExpected) {
        if ([string]$storeManifest.upload_file -ne (Split-Path -Leaf $storeUploadPath) -or
            [string]$storeManifest.upload_sha256 -ne $storeUploadHash -or
            [long]$storeManifest.upload_size -ne $storeUploadSize) {
            throw "Store msixupload 的文件名、大小或 SHA256 与清单不一致，拒绝发布"
        }
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $storeUploadArchive = [System.IO.Compression.ZipFile]::OpenRead($storeUploadPath)
        try {
            $uploadExpected = @{
                ([System.IO.Path]::GetFileName($storePackagePath)) = $storePackageSize
                ([System.IO.Path]::GetFileName($storeSymbolPath)) = $storeSymbolSize
            }
            $uploadEntries = @($storeUploadArchive.Entries | Where-Object { -not $_.FullName.EndsWith("/") })
            if ($uploadEntries.Count -ne $uploadExpected.Count) {
                throw "Store msixupload 条目数不正确，拒绝发布"
            }
            foreach ($uploadEntry in $uploadEntries) {
                if (-not $uploadExpected.ContainsKey($uploadEntry.FullName) -or
                    [long]$uploadEntry.Length -ne [long]$uploadExpected[$uploadEntry.FullName]) {
                    throw "Store msixupload 条目不正确：$($uploadEntry.FullName)"
                }
            }
        }
        finally {
            $storeUploadArchive.Dispose()
        }
    }

    if (-not [string]::Equals(
            [string]$storeManifest.app_payload_sha256,
            [string]$packageIntegrity.app_payload_sha256,
            [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Store 清单与 Setup 完整性清单记录的应用负载不一致，拒绝发布"
    }
    Assert-StorePayloadManifest `
        -Manifest $storeManifest `
        -Version $version `
        -AppDir $payloadAppDir
    [void](Assert-AppPayloadMatchesArchive `
        -AppDir $payloadAppDir `
        -ArchivePath $storePackagePath `
        -ExcludeRelativePrefixes @("runtime-seed/"))

    $editionMarkerJson = Get-ArchiveTextEntry `
        -ArchivePath $storePackagePath `
        -EntryName $brand.PackageEditionMarker
    try {
        $editionMarker = $editionMarkerJson | ConvertFrom-Json
    }
    catch {
        throw "Store 包内 $($brand.PackageEditionMarker) 不是合法 JSON，拒绝发布"
    }
    if ([string]$editionMarker.edition -ne "store" -or
        [string]$editionMarker.app_version -ne $version -or
        [string]$editionMarker.package_identity -ne [string]$storeManifest.identity_name -or
        [string]$editionMarker.package_version -ne [string]$storeManifest.package_version) {
        throw "Store 包内身份或版本标记与清单不一致，拒绝发布"
    }

    $appxManifestText = Get-ArchiveTextEntry `
        -ArchivePath $storePackagePath `
        -EntryName "AppxManifest.xml"
    try {
        [xml]$appxManifest = $appxManifestText
    }
    catch {
        throw "Store 包内 AppxManifest.xml 不是合法 XML，拒绝发布"
    }
    $appxIdentity = $appxManifest.Package.Identity
    if ([string]$appxIdentity.Name -ne [string]$storeManifest.identity_name -or
        [string]$appxIdentity.Version -ne [string]$storeManifest.package_version) {
        throw "Store 包 AppxManifest 身份或版本与清单不一致，拒绝发布"
    }

    $storePackageIncluded = $true
    if ($storePackageRequired) {
        $notesTextForStore = Get-Content -LiteralPath $notesFullPath -Raw -Encoding UTF8
        if (-not $notesTextForStore.Contains($brand.ArtifactPrefix + "_Store_", [System.StringComparison]::Ordinal) -or
            -not $notesTextForStore.Contains(".msixupload", [System.StringComparison]::Ordinal)) {
            throw "发布笔记缺少 Microsoft Store 资产说明；请在《下载与更新说明》中写明 $($brand.ArtifactPrefix)_Store_vX.Y.Z.msixupload 提交到 Partner Center"
        }
    }
}

# 更新清单声明本版随包提供 LauncherPatch（launcher_package.version == 本版版本）时，
# 产物目录里必须真的有一份 LauncherPatch：以前这里是 Test-Path 静默跳过，于是出现过
# "重建了启动器基线、update JSON 也指向它，但补丁包没上传"——用户端启动器更新会 404。
# 声明了就必须找到，找不到直接失败，不允许静默降级。
$manifestLauncherPackage = $null
try {
    $manifestLauncherPackage = (Get-Content -Raw -Encoding UTF8 $updateJsonPath | ConvertFrom-Json).launcher_package
}
catch {
    throw "更新清单不是合法 JSON：$updateJsonPath"
}
$manifestLauncherVersion = if ($null -ne $manifestLauncherPackage) {
    [string]$manifestLauncherPackage.version
}
else {
    ""
}
$launcherPatchDeclared = if ($null -ne $manifestLauncherPackage -and
    $null -ne $manifestLauncherPackage.PSObject.Properties["published_with_release"]) {
    [bool]$manifestLauncherPackage.published_with_release
}
else {
    -not [string]::IsNullOrWhiteSpace($manifestLauncherVersion) -and
        $manifestLauncherVersion -eq $version
}
if ($launcherPatchDeclared -and -not (Test-Path -LiteralPath $launcherPatchPath)) {
    throw "更新清单声明本版提供 LauncherPatch v$manifestLauncherVersion，但产物目录里没有 $(Split-Path -Leaf $launcherPatchPath)："
        + "先把启动器补丁包放进产物目录（见 docs/development/RELEASE_AND_RUNTIME.md 的启动器基线一节）再发布"
}

$githubAssets = @($setupPath, $updateJsonPath)
$giteeAssets = @($updateJsonPath)
if ($giteeSetupIncluded) {
    $giteeAssets = @($setupPath) + $giteeAssets
}
elseif (-not [string]::IsNullOrWhiteSpace($giteeBridgeInstallerPath)) {
    $giteeAssets = @($giteeBridgeInstallerPath) + $giteeAssets
}
if (Test-Path -LiteralPath $appPatchPath) {
    $githubAssets += $appPatchPath
    $giteeAssets += $appPatchPath
}
if (Test-Path -LiteralPath $launcherPatchPath) {
    $githubAssets += $launcherPatchPath
    $giteeAssets += $launcherPatchPath
}

# 产物一致性守卫：AppPatch 里必须装着本次构建出来的主程序集（哈希比对）。
# 只看"补丁包存在"不够 —— 它可能是别处、别的提交构建出来的旧文件；这次现场之所以要返工，
# 就是包看着是新的、里面却是旧的。这里把 AppPatch 解开，跟产物目录里的同一份程序集逐个比对。
if (Test-Path -LiteralPath $appPatchPath) {
    $guardTmpDir = Join-Path ([System.IO.Path]::GetTempPath()) ("epm-patch-guard-" + [System.Guid]::NewGuid().ToString("N"))
    Expand-Archive -LiteralPath $appPatchPath -DestinationPath $guardTmpDir -Force
    try {
        foreach ($assemblyName in @("ExpressPackingMonitoring.dll", "ExpressPackingMonitoring.UpdateCore.dll")) {
            $fromPayload = Join-Path $payloadAppDir $assemblyName
            $fromPatch = Join-Path (Join-Path $guardTmpDir "files") $assemblyName
            if (-not (Test-Path -LiteralPath $fromPayload) -or -not (Test-Path -LiteralPath $fromPatch)) {
                continue
            }
            $payloadHash = (Get-FileHash -LiteralPath $fromPayload -Algorithm SHA256).Hash
            $patchHash = (Get-FileHash -LiteralPath $fromPatch -Algorithm SHA256).Hash
            if (-not [string]::Equals($payloadHash, $patchHash, [System.StringComparison]::OrdinalIgnoreCase)) {
                throw "$assemblyName 在 AppPatch 与产物目录里不一致（AppPatch 可能是旧文件或别处构建的），停止发布"
            }
        }
    }
    finally {
        Remove-Item -LiteralPath $guardTmpDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}

# 标题按文档固定成 v<X.Y.Z> <一句话内容>，用归一化后的版本号而不是原 tag，
# 这样 tag 少写 v 或带后缀时，标题仍然与产物名一致。
if ([string]::IsNullOrWhiteSpace($Title)) {
    if (-not $ValidateOnly) {
        throw "必须用 -Title 写一句话概括本版最核心的变化（例如「采集预览迁移 GPU 与存储判定重做」），不能只写版本号"
    }
    $releaseTitle = $releaseTag
}
else {
    $releaseTitle = "$releaseTag $Title"
}

# 更新清单的标题和摘要以前总要手工补，现在改成发布前必须已经是填好的内容。
# 顺带守卫：产物里已经有 AppPatch 时，清单必须带上它，否则启动器拿不到增量更新。
Assert-UpdateManifestReady -UpdateJsonPath $updateJsonPath -ExpectedTitle $releaseTitle -AppPatchPath $appPatchPath

# 发布笔记必须覆盖上一个正式版以来的全部提交：先生成清单，再要求人工确认。
$previousReleaseTag = Get-PreviousFormalReleaseTag -RepoRoot $repoRoot -ReleaseTag $releaseTag
$commitChecklist = Write-ReleaseCommitChecklist `
    -RepoRoot $repoRoot `
    -PackageRoot $packageRoot `
    -NormalizedVersion $version `
    -FromTag $previousReleaseTag `
    -ToRef $releaseTag

Write-Host ""
Write-Host "提交范围 $($commitChecklist.Range)（上一个正式版：$(if ([string]::IsNullOrWhiteSpace($previousReleaseTag)) { '无' } else { $previousReleaseTag })）"
Write-Host "提交数：$($commitChecklist.Count)，清单：$(Split-Path -Leaf $commitChecklist.Path)"
if (-not $ConfirmCommitCoverage) {
    Write-Host ""
    Write-Host "以下提交都必须能在 $notesFileName 里找到对应说明："
    Get-ReleaseCommitSubjects -RepoRoot $repoRoot -FromTag $previousReleaseTag -ToRef $releaseTag |
        ForEach-Object { Write-Host "    $_" }
    Write-Host ""
    throw "发布笔记尚未确认覆盖上述 $($commitChecklist.Count) 个提交；逐条核对后加 -ConfirmCommitCoverage 重新执行（只想先校验加 -ValidateOnly）"
}

Assert-Command -Name "gh" -Hint "GitHub Release 无法创建；安装 CLI 后配置软件配置指定的发布 token"
Assert-Command -Name "gitee" -Hint "Gitee Release 无法创建；安装 CLI 后配置软件配置指定的发布 token"

$githubTokenSource = Import-GitHubReleaseAppInstallationToken -Brand $brand
if ($ValidateOnly) {
    Write-Host ""
    Write-Host "仅校验模式：产物、发布笔记与更新清单均通过，未创建、未上传"
    exit 0
}

if (-not (Test-GitHubReleaseAuthentication -Repository $repoSlug -RepoRoot $repoRoot)) {
    throw "GitHub 发布必须使用软件配置指定的专用发布 token；当前认证不可用或没有仓库写入权限"
}

# Gitee 令牌固定来自软件配置或默认机器人 token 文件；绝不回退到个人 CLI 登录态。
$giteeTokenSource = Import-GiteeReleaseBotToken -Brand $brand
if (-not (Test-GiteeAuthentication -Repository $repoSlug -RepoRoot $repoRoot -Brand $brand)) {
    throw "Gitee 发布必须使用软件配置指定的专用发布 token；个人 CLI 登录态不会用于远端写入"
}

Write-Host "发布 $tag"
Write-Host "  标题   $releaseTitle"
Write-Host "  笔记   $notesFullPath"
Write-Host "  GitHub 令牌来源：$githubTokenSource"
Write-Host "  Gitee 令牌来源：$giteeTokenSource"
Write-Host "  GitHub 资产："
$githubAssets | ForEach-Object { Write-Host "    $(Split-Path -Leaf $_)" }
Write-Host "  Gitee 资产："
$giteeAssets | ForEach-Object { Write-Host "    $(Split-Path -Leaf $_)" }
if ($storePackageIncluded) {
    Write-Host "  Microsoft Store（Partner Center，不上传 GitHub/Gitee Release）："
    Write-Host "    $storePackagePath"
}

Write-Host ""
Write-Host "==> GitHub Release"
& gh release view $tag --repo $repoSlug *> $null
if ($LASTEXITCODE -eq 0) {
    if ($UpdateNotes) {
        & gh release edit $tag --repo $repoSlug --title $releaseTitle --notes-file $notesFullPath
        if ($LASTEXITCODE -ne 0) {
            throw "GitHub Release 正文更新失败"
        }
        Write-Host "GitHub 上 $tag 已存在，正文与标题已按发布笔记更新"
    }
    else {
        Write-Host "GitHub 上 $tag 已存在，跳过创建（要更新正文加 -UpdateNotes）"
    }

    if ($ReplaceAssets) {
        $staleGitHubAssets = @(Get-StaleGitHubAssets `
            -Repository $repoSlug `
            -Tag $tag `
            -Assets $githubAssets)
        foreach ($asset in $staleGitHubAssets) {
            & gh release upload $tag $asset --repo $repoSlug --clobber
            if ($LASTEXITCODE -ne 0) {
                throw "GitHub 附件替换失败：$(Split-Path -Leaf $asset)"
            }
        }
        if ($staleGitHubAssets.Count -eq 0) {
            Write-Host "GitHub 附件与本地产物一致，无需替换"
        }
        else {
            Write-Host "GitHub 附件已替换：$(($staleGitHubAssets | ForEach-Object { Split-Path -Leaf $_ }) -join '、')"
        }
    }
}
else {
    $ghArgs = @("release", "create", $tag) + $githubAssets +
        @("--repo", $repoSlug, "--title", $releaseTitle, "--notes-file", $notesFullPath)
    if ($Prerelease) { $ghArgs += "--prerelease" }

    # 公网到 GitHub 偶发连不上，重试几次再判失败。
    $created = $false
    foreach ($attempt in 1..5) {
        & gh @ghArgs
        if ($LASTEXITCODE -eq 0) { $created = $true; break }
        if ($attempt -lt 5) { Start-Sleep -Seconds 10 }
    }
    if (-not $created) {
        throw "GitHub Release 创建失败"
    }
}

Write-Host ""
Write-Host "==> Gitee Release"
& gitee release view $tag --repo $repoSlug *> $null
$giteeReleaseExisted = ($LASTEXITCODE -eq 0)
if ($LASTEXITCODE -eq 0) {
    if ($UpdateNotes) {
        $existingNotesText = Get-Content -LiteralPath $notesFullPath -Raw
        & gitee release edit --repo $repoSlug --name $releaseTitle --notes $existingNotesText $tag *> $null
        if ($LASTEXITCODE -ne 0) {
            throw "Gitee Release 正文更新失败"
        }
        Write-Host "Gitee 上 $tag 已存在，正文与标题已按发布笔记更新"
    }
    else {
        Write-Host "Gitee 上 $tag 已存在，跳过创建（要更新正文加 -UpdateNotes）"
    }
}
else {
    $notesText = Get-Content -LiteralPath $notesFullPath -Raw
    $giteeArgs = @(
        "release", "create",
        "--repo", $repoSlug,
        "--tag", $tag,
        "--target", "main",
        "--name", $releaseTitle,
        "--notes", $notesText)
    if ($Prerelease) { $giteeArgs += "--prerelease" }

    & gitee @giteeArgs *> $null
    if ($LASTEXITCODE -ne 0) {
        throw "Gitee Release 创建失败"
    }
}

# 只更新正文时不要重复上传附件，避免 Gitee 上出现同名重复文件。
if ($ReplaceAssets -and $giteeReleaseExisted) {
    $giteeReleaseId = Get-GiteeReleaseId -Repository $repoSlug -Tag $tag
    # 只保留与本次尺寸策略一致的安装入口，避免同一版本同时挂多个安装向导。
    $alternateSetupNames = if ($giteeSetupIncluded) {
        @(
            "$($brand.ArtifactPrefix)_Setup_no-runtime_$releaseTag.exe",
            "$($brand.ArtifactPrefix)_StoreInstaller_$releaseTag.exe"
        )
    }
    else {
        @(
            (Split-Path -Leaf $setupPath),
            "$($brand.ArtifactPrefix)_Setup_no-runtime_$releaseTag.exe"
        )
    }
    foreach ($alternateSetupName in $alternateSetupNames) {
        $removedAlternate = Remove-GiteeReleaseAttachmentByName `
            -Repository $repoSlug `
            -ReleaseId $giteeReleaseId `
            -FileName $alternateSetupName
        if ($removedAlternate -gt 0) {
            Write-Host "Gitee 旧安装包已删除 $removedAlternate 个：$alternateSetupName"
        }
    }
    $staleGiteeAssets = @(Get-StaleGiteeAssets `
        -Repository $repoSlug `
        -ReleaseId $giteeReleaseId `
        -Assets $giteeAssets)
    foreach ($asset in $staleGiteeAssets) {
        $assetName = Split-Path -Leaf $asset
        $removed = Remove-GiteeReleaseAttachmentByName `
            -Repository $repoSlug `
            -ReleaseId $giteeReleaseId `
            -FileName $assetName
        Write-Host "Gitee 旧附件 $(if ($removed -gt 0) { "已删除 $removed 个" } else { "不存在" })：$assetName"
        & gitee release upload --repo $repoSlug $tag $asset *> $null
        if ($LASTEXITCODE -ne 0) {
            throw "Gitee 附件替换失败：$assetName"
        }
    }
    if ($staleGiteeAssets.Count -eq 0) {
        Write-Host "Gitee 附件与本地产物一致，无需替换"
    }
    else {
        Write-Host "Gitee 附件已替换：$(($staleGiteeAssets | ForEach-Object { Split-Path -Leaf $_ }) -join '、')"
    }
}
elseif ($giteeReleaseExisted -and -not $ReplaceAssets) {
    Write-Host "Gitee 附件保持原样（要替换附件加 -ReplaceAssets）"
}
else {
    foreach ($asset in $giteeAssets) {
        & gitee release upload --repo $repoSlug $tag $asset *> $null
        if ($LASTEXITCODE -ne 0) {
            throw "Gitee 附件上传失败：$(Split-Path -Leaf $asset)"
        }
    }
    Write-Host "Gitee 附件已上传（Gitee 会把文件名里的 + 显示成空格，属正常）"
}

Write-Host ""
Write-Host "GitHub 与 Gitee Release 均已就绪：$tag"
$giteeAttachmentsKept = $giteeReleaseExisted -and -not $ReplaceAssets
if ($giteeSetupIncluded) {
    if ($giteeAttachmentsKept) {
        Write-Host ("Gitee 安装入口沿用现有附件（完整 Setup {0:N1} MB 小于 100MB）" -f ($setupSize / 1MB))
    }
    else {
        Write-Host ("Gitee 已直接上传完整 Setup（{0:N1} MB，小于 100MB）" -f ($setupSize / 1MB))
    }
}
else {
    if ($giteeAttachmentsKept) {
        Write-Host ("Gitee 附件保持原样；完整 Setup {0:N1} MB 达到 100MB 限制，安装入口应为商店桥接安装器" -f ($setupSize / 1MB))
    }
    else {
        Write-Host ("Gitee 未上传完整 Setup（{0:N1} MB，达到 100MB 限制），已上传商店桥接安装器：$(Split-Path -Leaf $giteeBridgeInstallerPath)" -f ($setupSize / 1MB))
    }
}
if ($storePackageIncluded) {
    Write-Host ""
    Write-Host "Microsoft Store 包已通过发布校验，等待提交 Partner Center："
    Write-Host "  $storePackagePath"
    Write-Host "GitHub/Gitee 资产与商店包属于同一次发布；不要把 MSIX 传到 GitHub/Gitee Release。"
}
