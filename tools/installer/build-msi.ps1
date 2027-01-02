<#
  打 MSI 安装包（docs/design/release.md 第 13 节、第 3b 步）。在仓库根目录：
    powershell -ExecutionPolicy Bypass -File tools\installer\build-msi.ps1
  版本号默认用 tools\installer\version.json 的 Version，也可以 -Version 1.0.1.0。
  1. 编出不打包、自包含的应用（.NET 和 Windows App SDK 都带上）到 obj\installer\app，exe 的文件版本 = 版本号
  2. 从 Package.appxmanifest 读图片、视频的扩展名，写 obj\installer\Exts.wxi（文件关联和打包版一致）
  3. 编 WiX 工程，MSI 输出到 -OutDir（默认 bin\Installer\），另存一份 SmartPhoto-<版本>.msi，
     打印 SHA-256 和要填进 smartphoto-site/_config.yml 的三行（发布步骤见 docs/design/release.md 第 3c 步）
  不签名（第 13.6 节第 1 条）。
#>
param([string]$Version = "", [string]$OutDir = "bin\Installer\")
$ErrorActionPreference = "Stop"
$root = Resolve-Path (Join-Path $PSScriptRoot "..\..")
Set-Location $root

if (-not $Version) { $Version = (Get-Content "tools\installer\version.json" -Raw -Encoding UTF8 | ConvertFrom-Json).Version }
if ($Version -notmatch '^\d+\.\d+\.\d+\.\d+$') { throw "版本号要四段：$Version" }

# 卡通化的计算程序（不在 git 里）
& (Join-Path $root "tools\cartoon\get-sdcli.ps1")

$app = Join-Path $root "obj\installer\app"
if (Test-Path $app) { Remove-Item $app -Recurse -Force }
dotnet publish SmartPhoto.csproj -c Release -p:Platform=x64 -p:PublishProfile=win-x64.pubxml `
    -p:WindowsPackageType=None -p:WindowsAppSDKSelfContained=true -p:Version=$Version -p:PublishDir="$app\" -v:m -nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败（$LASTEXITCODE）" }
if (-not (Test-Path "$app\cartoon\sd-cli.exe")) { throw "发布的文件里没有 cartoon\sd-cli.exe" }
# 调试符号不装
Get-ChildItem $app -Recurse -Filter *.pdb | Remove-Item

[xml]$m = Get-Content "Package.appxmanifest" -Raw -Encoding UTF8
$ns = New-Object System.Xml.XmlNamespaceManager($m.NameTable)
$ns.AddNamespace("uap", "http://schemas.microsoft.com/appx/manifest/uap/windows10")
function Get-Exts($name) {
    ($m.SelectNodes("//uap:FileTypeAssociation[@Name='$name']//uap:FileType", $ns) | ForEach-Object { $_.InnerText.Trim().ToLowerInvariant() }) -join ";"
}
$image = Get-Exts "smartphoto.image"; $video = Get-Exts "smartphoto.video"
if (-not $image -or -not $video) { throw "清单里没读到扩展名" }
@"
<?xml version="1.0" encoding="utf-8"?>
<Include>
  <?define ImageExts="$image" ?>
  <?define VideoExts="$video" ?>
</Include>
"@ | Set-Content "obj\installer\Exts.wxi" -Encoding UTF8
Write-Host "图片 $($image.Split(';').Count) 种，视频 $($video.Split(';').Count) 种"

dotnet build tools\installer\SmartPhoto.Installer.wixproj -c Release -p:AppDir="$app" -p:ProductVersion=$Version -p:OutputPath="$(Join-Path $root $OutDir)" -v:m -nologo
if ($LASTEXITCODE -ne 0) { throw "WiX 编译失败（$LASTEXITCODE）" }
$built = Get-ChildItem (Join-Path $root $OutDir) -Recurse -Filter SmartPhoto.msi | Select-Object -First 1
# 下载页按 SmartPhoto-<版本>.msi 链接（smartphoto-site 的 GitHub Releases，标签 v<版本>）
$msi = Copy-Item $built.FullName (Join-Path $built.DirectoryName "SmartPhoto-$Version.msi") -Force -PassThru
$hash = (Get-FileHash $msi.FullName -Algorithm SHA256).Hash
"{0}  {1} MB  SHA-256 {2}" -f $msi.FullName, [math]::Round($msi.Length / 1MB), $hash
"smartphoto-site 的 _config.yml：msi_version: `"$Version`"  msi_sha256: `"$hash`"  msi_size_mb: `"$([math]::Round($msi.Length / 1MB))`""
