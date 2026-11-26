# 用 .NET SDK 自带的 Roslyn 编译单文件 exe，不需要 Visual Studio
# 用法：pwsh .\build.ps1

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path

# 找 csc.dll：优先 dotnet SDK 的 Roslyn，其次 MSBuild 自带的 Roslyn
$csc = Get-ChildItem "C:\Program Files\dotnet\sdk\*\Roslyn\bincore\csc.dll" -ErrorAction SilentlyContinue |
        Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
if (-not $csc) {
    $csc = Get-ChildItem "C:\Program Files\Microsoft Visual Studio\*\*\MSBuild\Current\Bin\Roslyn\csc.exe" -ErrorAction SilentlyContinue |
            Select-Object -First 1 -ExpandProperty FullName
}
if (-not $csc) { throw '找不到 csc，请先安装 .NET SDK' }

# .NET Framework 4.x 参考程序集（Windows 自带）
$fx = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
if (-not (Test-Path $fx)) { $fx = 'C:\Windows\Microsoft.NET\Framework\v4.0.30319' }
if (-not (Test-Path $fx)) { throw '找不到 .NET Framework 4.x 运行时' }

$refs = @('mscorlib.dll', 'System.dll', 'System.Core.dll', 'System.Drawing.dll',
          'System.Windows.Forms.dll', 'System.Web.Extensions.dll', 'System.Net.Http.dll') |
        ForEach-Object { '/r:"' + (Join-Path $fx $_) + '"' }

$out = Join-Path $root '八线软件管家.exe'
$argv = @('/nologo', '/nostdlib+', '/target:winexe', '/platform:anycpu', '/optimize+',
          ('/out:"' + $out + '"'),
          ('/win32manifest:"' + (Join-Path $root 'app.manifest') + '"')) + $refs +
        @('"' + (Join-Path $root 'FastStore8.cs') + '"')

& dotnet $csc @argv
if ($LASTEXITCODE -ne 0) { throw "编译失败，退出码 $LASTEXITCODE" }
Write-Host ("已生成 " + $out + "  " + (Get-Item $out).Length + " 字节")
