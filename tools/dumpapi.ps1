param([string[]]$Patterns)

$ErrorActionPreference = 'Stop'
$root = Join-Path $env:USERPROFILE '.nuget\packages'
$asmPaths = @()
foreach ($p in @('vortice.direct3d11','vortice.dxgi','vortice.d3dcompiler','vortice.directx','vortice.mathematics')) {
    $dir = Join-Path $root "$p\3.8.3"
    if (-not (Test-Path $dir)) { $dir = (Get-ChildItem (Join-Path $root $p) -Directory | Sort-Object Name | Select-Object -Last 1).FullName }
    $asmPaths += (Get-ChildItem $dir -Recurse -Filter '*.dll' | Where-Object { $_.Name -notmatch 'ref|analyzers|resources' } | Select-Object -ExpandProperty FullName)
}
$loaded = @()
foreach ($a in $asmPaths) {
    try {
        $an = [System.Reflection.AssemblyName]::GetAssemblyName($a)
        $loaded += [System.Reflection.Assembly]::LoadFrom($a)
    } catch {}
}

function Dump([string]$pattern) {
    $rx = [regex]::new($pattern, 'IgnoreCase')
    foreach ($asm in $loaded) {
        foreach ($t in $asm.GetExportedTypes()) {
            if (-not $rx.IsMatch($t.FullName)) { continue }
            Write-Output "=== $($t.FullName) ==="
            foreach ($m in $t.GetMethods([System.Reflection.BindingFlags]::Public -bor [System.Reflection.BindingFlags]::Static -bor [System.Reflection.BindingFlags]::Instance -bor [System.Reflection.BindingFlags]::DeclaredOnly)) {
                $ps = ($m.GetParameters() | ForEach-Object {
                    $pre = if ($_.IsOut) { 'out ' } elseif ($_.ParameterType.IsByRef) { 'ref ' } else { '' }
                    "$pre$($_.ParameterType.Name) $($_.Name)"
                }) -join ', '
                Write-Output ("  " + $m.Name + '(' + $ps + ') -> ' + $m.ReturnType.Name)
            }
            foreach ($p in $t.GetProperties([System.Reflection.BindingFlags]::Public -bor [System.Reflection.BindingFlags]::Static -bor [System.Reflection.BindingFlags]::Instance -bor [System.Reflection.BindingFlags]::DeclaredOnly)) {
                Write-Output ("  PROP " + $p.PropertyType.Name + ' ' + $p.Name)
            }
            foreach ($f in $t.GetFields([System.Reflection.BindingFlags]::Public -bor [System.Reflection.BindingFlags]::Static -bor [System.Reflection.BindingFlags]::DeclaredOnly)) {
                if ($f.IsEnum) {
                    $names = [Enum]::GetNames($f) -join ', '
                    Write-Output ("  ENUM " + $f.Name + ': ' + $names)
                }
            }
        }
    }
}

if (-not $Patterns) { $Patterns = @('.*') }
foreach ($p in $Patterns) { Dump $p }
