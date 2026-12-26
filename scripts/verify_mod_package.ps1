$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$failures = 0

function Fail([string]$msg) {
  Write-Host "[FAIL] $msg" -ForegroundColor Red
  $script:failures++
}

function Pass([string]$msg) {
  Write-Host "[ OK ] $msg" -ForegroundColor Green
}

# 1. Required package artifacts
foreach ($rel in @(
  "About\About.xml",
  "About\Preview.png",
  "LoadFolders.xml",
  "Defs\OptimizationDefs.xml",
  "Languages\English\Keyed\PerformanceEnhancer.xml",
  "Languages\Japanese\Keyed\PerformanceEnhancer.xml",
  "1.7\Assemblies\PerformanceEnhancer.dll"
)) {
  $full = Join-Path $root $rel
  if (Test-Path $full) {
    Pass "Exists: $rel"
  } else {
    Fail "Missing required artifact: $rel"
  }
}

# 2. Validate XML well-formedness
$xmlFiles = @(
  "About\About.xml",
  "LoadFolders.xml",
  "Defs\OptimizationDefs.xml",
  "Languages\English\Keyed\PerformanceEnhancer.xml",
  "Languages\Japanese\Keyed\PerformanceEnhancer.xml"
)
foreach ($rel in $xmlFiles) {
  try {
    [void][xml](Get-Content (Join-Path $root $rel) -Raw -Encoding UTF8)
    Pass "Valid XML: $rel"
  } catch {
    Fail "Invalid XML in ${rel}: $($_.Exception.Message)"
  }
}

# 3. Verify EN/JA keyed strings match
[xml]$en = Get-Content (Join-Path $root "Languages\English\Keyed\PerformanceEnhancer.xml") -Raw -Encoding UTF8
[xml]$ja = Get-Content (Join-Path $root "Languages\Japanese\Keyed\PerformanceEnhancer.xml") -Raw -Encoding UTF8
$enKeys = @($en.LanguageData.ChildNodes | ForEach-Object { $_.Name }) | Sort-Object
$jaKeys = @($ja.LanguageData.ChildNodes | ForEach-Object { $_.Name }) | Sort-Object
$missingJa = $enKeys | Where-Object { $jaKeys -notcontains $_ }
$extraJa = $jaKeys | Where-Object { $enKeys -notcontains $_ }
if ($missingJa.Count -eq 0 -and $extraJa.Count -eq 0) {
  Pass "EN/JA keyed strings match ($($enKeys.Count) keys)"
} else {
  Fail "EN/JA mismatch. MissingJA=$($missingJa -join ',') ExtraJA=$($extraJa -join ',')"
}

# 4. Verify Assemblies folder contains only PerformanceEnhancer.dll
$asmFiles = @(Get-ChildItem (Join-Path $root "1.7\Assemblies") -File | Select-Object -ExpandProperty Name)
if ($asmFiles.Count -eq 1 -and $asmFiles[0] -eq "PerformanceEnhancer.dll") {
  Pass "Clean Assemblies folder: PerformanceEnhancer.dll only"
} else {
  Fail "Unexpected files in 1.7\Assemblies: $($asmFiles -join ', ')"
}

# 5. Verify Def moduleIds appear in registered bootstrap/module sources
[xml]$defs = Get-Content (Join-Path $root "Defs\OptimizationDefs.xml") -Raw -Encoding UTF8
$csText = (Get-ChildItem (Join-Path $root "PerformanceEnhancer") -Filter "*.cs" -Recurse |
  Where-Object { $_.FullName -notmatch "\\obj\\|\\bin\\" } |
  ForEach-Object { Get-Content $_.FullName -Raw }) -join "`n"
$moduleIds = @($defs.Defs.ChildNodes | ForEach-Object { $_.moduleId })
$missingIds = $moduleIds | Where-Object { $csText -notmatch [regex]::Escape("`"$_`"") }
if ($missingIds.Count -eq 0) {
  Pass "All $($moduleIds.Count) Def moduleIds exist in C# sources"
} else {
  Fail "Unreferenced moduleIds in Defs: $($missingIds -join ', ')"
}

if ($failures -gt 0) {
  exit 1
}
Write-Host "Package verification passed." -ForegroundColor Cyan
