<#
  卡通化的计算程序（docs/design/cartoon-generative.md 第 5 节）：从 GitHub Releases 下载 stable-diffusion.cpp 的 Vulkan 版，
  核对 sha256，只留要用的文件，加上微软的 VC++ 运行库（干净的 Windows 上没有），放到 obj\cartoon-tool。
  SmartPhoto.csproj 把那个文件夹复制到输出的 cartoon\；没跑过这个脚本也能编译，只是没有卡通化。在仓库根目录：
    powershell -ExecutionPolicy Bypass -File tools\cartoon\get-sdcli.ps1
  已经有了、而且是这一版就什么都不做。换版本：改 $Tag、$Name、$Sha256，然后重跑 CartoonRealTests。
#>
$ErrorActionPreference = "Stop"
$ProgressPreference = "SilentlyContinue"   # 不然 Invoke-WebRequest 很慢
$Tag = "master-1352-400a530"
$Name = "sd-master-400a530-bin-win-vulkan-x64.zip"
$Sha256 = "8deed846e8ca3d3aff009f64bbde37b23719b9484e8fd091382640bfecce694a"
$Runtime = "vcruntime140.dll", "vcruntime140_1.dll", "msvcp140.dll", "msvcp140_codecvt_ids.dll", "vcomp140.dll"

$root = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$out = Join-Path $root "obj\cartoon-tool"
$cache = Join-Path $root "obj\cartoon-download"
$stamp = Join-Path $root "obj\cartoon-tool.version"
if ((Test-Path $stamp) -and (Get-Content $stamp -Raw).Trim() -eq $Sha256 -and (Test-Path "$out\sd-cli.exe") -and -not ($Runtime | Where-Object { -not (Test-Path "$out\$_") })) {
    Write-Host "卡通化的计算程序已经有了：$out"
    exit 0
}

New-Item -ItemType Directory -Force $cache | Out-Null
$zip = Join-Path $cache $Name
if (-not (Test-Path $zip) -or (Get-FileHash $zip -Algorithm SHA256).Hash -ne $Sha256) {
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    Invoke-WebRequest "https://github.com/leejet/stable-diffusion.cpp/releases/download/$Tag/$Name" -OutFile $zip -UseBasicParsing
    $hash = (Get-FileHash $zip -Algorithm SHA256).Hash
    if ($hash -ne $Sha256) { Remove-Item $zip; throw "下载的 $Name 校验失败：$hash" }
}

# 运行库：Visual Studio 自带的可再分发文件，取最新的一版
$redist = Get-ChildItem "$env:ProgramFiles\Microsoft Visual Studio\*\*\VC\Redist\MSVC\*\x64", "${env:ProgramFiles(x86)}\Microsoft Visual Studio\*\*\VC\Redist\MSVC\*\x64" -Directory -ErrorAction SilentlyContinue |
    Where-Object { (Get-ChildItem "$($_.FullName)\*.OpenMP\vcomp140.dll" -ErrorAction SilentlyContinue) -and (Get-ChildItem "$($_.FullName)\*.CRT\vcruntime140_1.dll" -ErrorAction SilentlyContinue) } |
    Sort-Object { [version]$_.Parent.Name } | Select-Object -Last 1
if (-not $redist) { throw "没找到 VC++ 运行库：要装 Visual Studio（或 Build Tools）的「使用 C++ 的桌面开发」" }

if (Test-Path $stamp) { Remove-Item $stamp }
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
Expand-Archive $zip $out
Remove-Item "$out\sd-server.exe", "$out\start-server.*"
foreach ($dll in $Runtime) {
    $file = Get-ChildItem "$($redist.FullName)\*.CRT\$dll", "$($redist.FullName)\*.OpenMP\$dll" -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $file) { throw "$($redist.FullName) 里没有 $dll" }
    $sign = Get-AuthenticodeSignature $file.FullName
    if ($sign.Status -ne "Valid" -or $sign.SignerCertificate.Subject -notmatch "O=Microsoft Corporation") { throw "$($file.FullName) 的签名不对" }
    Copy-Item $file.FullName $out
}
Set-Content $stamp $Sha256 -Encoding ASCII
"{0}：{1} 个文件，{2} MB，VC++ 运行库 {3}" -f $out, (Get-ChildItem $out -File).Count, [math]::Round((Get-ChildItem $out -File | Measure-Object Length -Sum).Sum / 1MB), $redist.Parent.Name
