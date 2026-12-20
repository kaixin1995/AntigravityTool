<#
.SYNOPSIS
    Antigravity 增强插件自研维护、升级诊断与热覆盖调试工具（面向开发者与 AI 助手）。

.DESCRIPTION
    支持以下模式：
      -Check          检查本机 Antigravity 版本、内置/热覆盖脚本版本，并运行增强层单元测试；加 -WithStandIn 时不重启客户端直接跑替身兼容演练。
      -HotDeploy      将仓库 src/Core.Enhancement/Injection/ 中改动过的脚本复制到软件热覆盖目录（scripts-override），
                      在软件内点「重新注入」即可免编译 C#、免重启 Antigravity 2 秒看效果！
      -ClearHotDeploy 清空软件热覆盖目录，恢复使用内置脚本。
      -Diagnose       自动抓取本机运行中的 Antigravity 的 /main.js 到 .local/，逐条检验 native-bindings.js 里的绑定特征并输出精确诊断报告。
      -DiffUpstream   仅拉取上游 WhiteBr1ck/agy-powertools 最新脚本到 .local/upstream-ref/ 并输出差异，绝不覆盖你的自定义修改。

.EXAMPLE
    .\scripts\adapt-antigravity.ps1 -Check -WithStandIn
    .\scripts\adapt-antigravity.ps1 -HotDeploy
    .\scripts\adapt-antigravity.ps1 -Diagnose
    .\scripts\adapt-antigravity.ps1 -DiffUpstream -File native-bindings.js
#>
[CmdletBinding()]
param(
    [switch]$Check,
    [switch]$WithStandIn,
    [switch]$HotDeploy,
    [switch]$ClearHotDeploy,
    [switch]$Diagnose,
    [switch]$DiffUpstream,
    [string]$Tag = "",
    [string]$File = "",
    [string]$Proxy = "",
    [string]$OverrideDir = ""
)

$ErrorActionPreference = 'Stop'
$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$InjectionDir = Join-Path $RepoRoot "src\Core.Enhancement\Injection"
$BundleCs = Join-Path $InjectionDir "InjectionBundle.cs"
$LocalDir = Join-Path $RepoRoot ".local"

if ([string]::IsNullOrWhiteSpace($OverrideDir)) {
    $appData = [Environment]::GetFolderPath('ApplicationData')
    $OverrideDir = Join-Path $appData "AntigravityAccountManager\enhancement\scripts-override"
}

$AllScripts = @(
    "native-bindings.js",
    "native-client.js",
    "native-i18n.js",
    "native-ui.js",
    "dashboard.mjs",
    "cache.mjs",
    "account-helpers.mjs",
    "zh-tw.mjs"
)
$LegacyScripts = @(
    "native-ssh-paste.mjs",
    "calendar-vendor.js",
    "native-panels.js"
)

function Get-InstalledAntigravityVersion {
    $candidates = @(
        (Join-Path $env:LOCALAPPDATA "Programs\Antigravity\Antigravity.exe"),
        (Join-Path $env:ProgramFiles "Antigravity\Antigravity.exe")
    )
    foreach ($p in $candidates) {
        if (Test-Path $p) {
            $ver = (Get-Item $p).VersionInfo.ProductVersion
            return [PSCustomObject]@{ Path = $p; Version = $ver }
        }
    }
    return $null
}

function Get-EmbeddedVersion {
    $text = Get-Content $BundleCs -Raw -Encoding UTF8
    if ($text -match 'public const string Version\s*=\s*"([^"]+)"') { return $Matches[1] }
    return "unknown"
}

function Write-Utf8Lf([string]$Path, [string]$Content) {
    $normalized = $Content -replace "`r`n", "`n"
    [System.IO.File]::WriteAllText($Path, $normalized, (New-Object System.Text.UTF8Encoding($false)))
}

function Invoke-CurlText([string]$Url) {
    $argsList = @("-sSL", "--fail", "--max-time", "20", "-H", "User-Agent: antigravity-adapt-script")
    if (-not [string]::IsNullOrWhiteSpace($Proxy)) {
        $argsList += @("--proxy", $Proxy)
    }
    $argsList += $Url
    $out = & curl.exe @argsList
    if ($LASTEXITCODE -ne 0) { throw "curl 请求失败 ($LASTEXITCODE): $Url" }
    return ($out -join "`n")
}

if (-not ($Check -or $HotDeploy -or $ClearHotDeploy -or $Diagnose -or $DiffUpstream)) {
    $Check = $true
}

if ($HotDeploy) {
    New-Item -ItemType Directory -Path $OverrideDir -Force | Out-Null
    $targets = if ([string]::IsNullOrWhiteSpace($File)) { $AllScripts } else { @($File) }
    $copied = 0
    foreach ($name in $targets) {
        $src = Join-Path $InjectionDir $name
        if (-not (Test-Path $src)) { throw "找不到脚本文件：$src" }
        $raw = [System.IO.File]::ReadAllText($src, [System.Text.Encoding]::UTF8)
        Write-Utf8Lf (Join-Path $OverrideDir $name) $raw
        $copied++
    }
    Write-Host "[HotDeploy] 已将 $copied 个脚本部署到热覆盖目录（LF）：$OverrideDir" -ForegroundColor Green
    Write-Host "            下一步：在 Antigravity Account Manager「Antigravity 增强」页点击右上角「重新注入」即可 2 秒生效。" -ForegroundColor Cyan
}

if ($ClearHotDeploy) {
    if (Test-Path $OverrideDir) {
        $removed = 0
        foreach ($name in ($AllScripts + $LegacyScripts + @("override-meta.json"))) {
            $p = Join-Path $OverrideDir $name
            if (Test-Path $p) { Remove-Item $p -Force; $removed++ }
        }
        Write-Host "[ClearHotDeploy] 已清除 $removed 个热覆盖文件，软件将回退使用内置脚本。" -ForegroundColor Yellow
    } else {
        Write-Host "[ClearHotDeploy] 热覆盖目录不存在，当前已使用内置脚本。"
    }
}

if ($Diagnose) {
    $installed = Get-InstalledAntigravityVersion
    $verLabel = if ($installed) { $installed.Version } else { "unknown" }
    Write-Host "[Diagnose] 本机 Antigravity 版本：$verLabel" -ForegroundColor Cyan
    $portFile = Join-Path ([Environment]::GetFolderPath('ApplicationData')) "Antigravity\DevToolsActivePort"
    if (-not (Test-Path $portFile)) {
        throw "未找到 $portFile。请先从本软件启动 Antigravity（带调试端口）后再运行 -Diagnose，或使用 -Check -WithStandIn 进行无重启替身演练。"
    }
    $port = (Get-Content $portFile -TotalCount 1).Trim()
    $rawTargets = (& curl.exe -sS --noproxy "*" --max-time 5 "http://127.0.0.1:$port/json/list") -join "`n"
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($rawTargets)) {
        throw "无法连接回环调试接口 http://127.0.0.1:$port/json/list，请确认 Antigravity 正在带调试端口运行。"
    }
    $targetsJson = $rawTargets | ConvertFrom-Json
    $hub = $targetsJson | Where-Object { $_.type -eq "page" -and $_.url -match '^https?://(127\.0\.0\.1|localhost|\[::1\]):\d+/' } | Select-Object -First 1
    if (-not $hub) {
        throw "在调试端口 $port 上未找到 Antigravity 主窗口页面。"
    }
    $origin = ([Uri]$hub.url).GetLeftPart([System.UriPartial]::Authority)
    Write-Host "[Diagnose] 命中窗口：$($hub.title) ($origin)" -ForegroundColor Cyan

    New-Item -ItemType Directory -Path $LocalDir -Force | Out-Null
    $mainJsPath = Join-Path $LocalDir "main-js-$verLabel.js"
    $diagNode = Join-Path $LocalDir "diag-bindings.mjs"

    # 通过 Node 按协议（http/https，忽略自签名证书）拉取本地回环 /main.js，并扫描 native-bindings.js 中的特征串
    $diagScript = @'
import fs from 'node:fs';
import http from 'node:http';
import https from 'node:https';

const [origin, bindingsPath, outMainPath] = process.argv.slice(2);
const fetchText = (url) => new Promise((resolve, reject) => {
  const isHttps = url.startsWith('https://');
  const mod = isHttps ? https : http;
  const opts = isHttps ? { rejectUnauthorized: false } : {};
  mod.get(url, opts, (res) => {
    if (res.statusCode !== 200) return reject(new Error(`HTTP ${res.statusCode} for ${url}`));
    const chunks = [];
    res.on('data', (c) => chunks.push(c));
    res.on('end', () => resolve(Buffer.concat(chunks).toString('utf8')));
  }).on('error', reject);
});

const mainJs = await fetchText(`${origin}/main.js`);
fs.writeFileSync(outMainPath, mainJs, 'utf8');
const bindingsSrc = fs.readFileSync(bindingsPath, 'utf8');

// 提取 native-bindings.js 中所有 find('KEY', ...) 里的静态关键字做快速存在性体检（支持识别 || 备选组）
const lines = bindingsSrc.split('\n');
const report = [];
for (const line of lines) {
  const m = line.match(/find(?:Optional)?\('([^']+)'/);
  if (!m) continue;
  const key = m[1];
  const expr = line.slice(line.indexOf('=>') + 2);
  // 按 && 拆成顶层子句；若子句内含 || 则只要组内任一字面量命中即通过
  const clauses = expr.split('&&');
  const missingLiterals = [];
  for (const clause of clauses) {
    if (/!s\.includes\(/.test(clause)) continue; // 排除取反条件
    const lits = [...clause.matchAll(/\.includes\('([^']+)'\)|\.startsWith\('([^']+)'\)|==='([^']+)'/g)]
      .map((x) => x[1] || x[2] || x[3]).filter(Boolean);
    if (lits.length === 0) continue;
    if (clause.includes('||')) {
      if (!lits.some((lit) => mainJs.includes(lit))) missingLiterals.push(`(${lits.join(' | ')})`);
    } else {
      for (const lit of lits) {
        if (!mainJs.includes(lit)) missingLiterals.push(lit);
      }
    }
  }
  report.push({ key, missingLiterals, ok: missingLiterals.length === 0 });
}

const broken = report.filter((r) => !r.ok);
console.log(`\n=== /main.js 静态特征体检（大小 ${(mainJs.length / 1024 / 1024).toFixed(2)} MB）===`);
console.log(`已保存至：${outMainPath}`);
console.log(`扫描绑定项：${report.length} 个 | 通过：${report.length - broken.length} 个 | 疑似失效：${broken.length} 个`);
if (broken.length > 0) {
  console.log('\n疑似失效的绑定特征（main.js 中已找不到对应字面量）：');
  for (const item of broken) {
    console.log(`  [FAIL] ${item.key} -> 缺失特征: ${item.missingLiterals.join(', ')}`);
  }
} else {
  console.log('全部静态特征均在当前 main.js 中命中！建议继续跑 StandInRehearsalTests 验证运行时唯一匹配。');
}
'@
    Write-Utf8Lf $diagNode $diagScript
    $nodeCmd = Get-Command node -ErrorAction SilentlyContinue
    $nodeExe = if ($nodeCmd) { $nodeCmd.Source } else { $null }
    if (-not $nodeExe) { $nodeExe = Join-Path $env:ProgramFiles "nodejs\node.exe" }
    if (-not (Test-Path $nodeExe)) { throw "未找到 node.exe，无法运行签名诊断。" }

    & $nodeExe $diagNode $origin (Join-Path $InjectionDir "native-bindings.js") $mainJsPath
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

if ($DiffUpstream) {
    New-Item -ItemType Directory -Path (Join-Path $LocalDir "upstream-ref") -Force | Out-Null
    $resolvedTag = $Tag
    if ([string]::IsNullOrWhiteSpace($resolvedTag)) {
        $relJson = Invoke-CurlText "https://api.github.com/repos/WhiteBr1ck/agy-powertools/releases/latest" | ConvertFrom-Json
        $resolvedTag = $relJson.tag_name
        Write-Host "[DiffUpstream] 上游最新 Release：$resolvedTag（$($relJson.html_url)）" -ForegroundColor Cyan
    }
    $targets = if ([string]::IsNullOrWhiteSpace($File)) { $AllScripts } else { @($File) }
    foreach ($name in $targets) {
        $url = "https://raw.githubusercontent.com/WhiteBr1ck/agy-powertools/$resolvedTag/lib/$name"
        $upstreamContent = Invoke-CurlText $url
        $refPath = Join-Path $LocalDir "upstream-ref\$name"
        Write-Utf8Lf $refPath $upstreamContent
        $localPath = Join-Path $InjectionDir $name
        $localContent = [System.IO.File]::ReadAllText($localPath, [System.Text.Encoding]::UTF8) -replace "`r`n", "`n"
        if ($localContent -eq ($upstreamContent -replace "`r`n", "`n")) {
            Write-Host "  [相同] $name" -ForegroundColor DarkGray
        } else {
            Write-Host "  [有差异] $name -> 已保存上游参考版到 $refPath" -ForegroundColor Yellow
            if (-not [string]::IsNullOrWhiteSpace($File)) {
                & git diff --no-index --color=always $localPath $refPath
            }
        }
    }
    Write-Host "[DiffUpstream] 提示：仅作参考，未改动仓库内任何脚本。可用 git diff --no-index 查看具体文件差异。" -ForegroundColor Green
}

if ($Check) {
    $installed = Get-InstalledAntigravityVersion
    $embedded = Get-EmbeddedVersion
    $overrideCount = 0
    if (Test-Path $OverrideDir) {
        $overrideCount = ($AllScripts | Where-Object { Test-Path (Join-Path $OverrideDir $_) }).Count
    }
    Write-Host "=== Antigravity 增强维护状态 ===" -ForegroundColor Cyan
    Write-Host ("  本机 Antigravity : " + $(if ($installed) { "$($installed.Version) ($($installed.Path))" } else { "未检测到" }))
    Write-Host "  软件内置脚本版本 : v$embedded"
    Write-Host "  热覆盖目录       : $OverrideDir（已覆盖 $overrideCount 个文件）"

    Write-Host "`n[Check] 运行 Core.Enhancement.Tests..." -ForegroundColor Cyan
    & dotnet test (Join-Path $RepoRoot "src\tests\Core.Enhancement.Tests\Core.Enhancement.Tests.csproj") -c Release --nologo
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    if ($WithStandIn) {
        Write-Host "`n[Check] 运行无重启替身演练 (AGY_STANDIN=1)..." -ForegroundColor Cyan
        $prev = $env:AGY_STANDIN
        $env:AGY_STANDIN = "1"
        try {
            & dotnet test (Join-Path $RepoRoot "src\tests\Core.Enhancement.Tests\Core.Enhancement.Tests.csproj") -c Release --nologo --filter StandInRehearsalTests
            if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        } finally {
            $env:AGY_STANDIN = $prev
        }
    }
}
