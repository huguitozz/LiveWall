param([Parameter(Mandatory)][string]$AssemblyPath)
$ErrorActionPreference = 'Stop'
$assembly = [Reflection.Assembly]::LoadFrom((Resolve-Path $AssemblyPath).Path)
$type = $assembly.GetType('LiveWall.Services.RustyFiles', $true)
$method = $type.GetMethod('IsOverlay', [Reflection.BindingFlags]'Static,NonPublic')
function Test-Overlay([string]$processName, [bool]$maximized, [int]$style, [bool]$expected) {
    $actual = $method.Invoke($null, [object[]]@($processName, $maximized, $style))
    if ($actual -ne $expected) { throw "Unexpected overlay classification for $processName ($maximized, $style)" }
}
Test-Overlay 'RustyFiles' $false ([int]::MinValue) $true
Test-Overlay 'rustyfiles' $false 0 $true
Test-Overlay 'rustyfiles' $true 0 $false
Test-Overlay 'rustyfiles' $false 0x00C00000 $false
Test-Overlay 'rustyfiles' $false 0x00040000 $false
Test-Overlay 'rustyfiles' $false 0x00010000 $false
Test-Overlay 'rustyfiles-helper' $false 0 $false
Test-Overlay 'game' $false ([int]::MinValue) $false
