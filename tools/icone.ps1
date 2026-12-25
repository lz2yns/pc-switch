# Dessine l'icône de PC Switch : un ordinateur dont l'écran contient les affaires de l'utilisateur.
# Usage : powershell -File tools\icone.ps1
param([string]$Sortie = (Join-Path $PSScriptRoot '..\src\App\Assets\PcSwitch.ico'), [string]$Apercu = '')

Add-Type -AssemblyName PresentationCore, WindowsBase
$tailles = 16, 20, 24, 32, 40, 48, 64, 128, 256

function New-Brush([string]$couleur) {
    $b = New-Object System.Windows.Media.SolidColorBrush ([System.Windows.Media.ColorConverter]::ConvertFromString($couleur)); $b.Freeze(); $b
}
$fond = New-Brush '#0B5C75'; $blanc = New-Brush '#FFFFFF'; $affaires = New-Brush '#F2AE49'

function New-Image([int]$n) {
    $visuel = New-Object System.Windows.Media.DrawingVisual
    $dc = $visuel.RenderOpen()
    # Sur les petites tailles, tout est calé sur des pixels entiers et on dessine moins de carrés.
    $petit = $n -le 24
    function Get-Part([double]$v) { if ($n -le 48) { [Math]::Round($v * $n) } else { $v * $n } }
    function Add-Shape($brosse, $x, $y, $l, $h, $r) { $dc.DrawRoundedRectangle($brosse, $null, (New-Object System.Windows.Rect $x, $y, $l, $h), $r, $r) }
    Add-Shape $fond 0 0 $n $n ($n * 0.21)
    $x = Get-Part $(if ($petit) { 0.12 } else { 0.16 }); $y = Get-Part $(if ($petit) { 0.14 } else { 0.19 }); $l = $n - 2 * $x; $h = Get-Part $(if ($petit) { 0.56 } else { 0.48 }); $bord = [Math]::Max(1, (Get-Part 0.05))
    Add-Shape $blanc $x $y $l $h ($n * 0.055)
    Add-Shape $fond ($x + $bord) ($y + $bord) ($l - 2 * $bord) ($h - 2 * $bord) ($n * 0.02)
    $bas = Get-Part $(if ($petit) { 0.06 } else { 0.09 })
    Add-Shape $blanc $bas ($y + $h + [Math]::Max(1, (Get-Part 0.035))) ($n - 2 * $bas) ([Math]::Max(1, (Get-Part 0.085))) ($n * 0.035)
    $colonnes = if ($petit) { 2 } else { 3 }; $lignes = if ($petit) { 1 } else { 2 }
    $ecranL = $l - 2 * $bord; $ecranH = $h - 2 * $bord
    $espace = [Math]::Max(1, (Get-Part 0.035))
    $c = [Math]::Min(($ecranL - ($colonnes + 1) * $espace) / $colonnes, ($ecranH - ($lignes + 1) * $espace) / $lignes)
    if ($n -le 48) { $c = [Math]::Floor($c) }
    $gx = $x + $bord + ($ecranL - ($colonnes * $c + ($colonnes - 1) * $espace)) / 2
    $gy = $y + $bord + ($ecranH - ($lignes * $c + ($lignes - 1) * $espace)) / 2
    if ($n -le 48) { $gx = [Math]::Round($gx); $gy = [Math]::Round($gy) }
    for ($ligne = 0; $ligne -lt $lignes; $ligne++) { for ($i = 0; $i -lt $colonnes; $i++) { Add-Shape $affaires ($gx + $i * ($c + $espace)) ($gy + $ligne * ($c + $espace)) $c $c ($n * 0.015) } }
    $dc.Close()
    $image = New-Object System.Windows.Media.Imaging.RenderTargetBitmap $n, $n, 96, 96, ([System.Windows.Media.PixelFormats]::Pbgra32)
    $image.Render($visuel); $image
}

function Get-Png($image) {
    $png = New-Object System.Windows.Media.Imaging.PngBitmapEncoder
    $png.Frames.Add([System.Windows.Media.Imaging.BitmapFrame]::Create($image))
    $flux = New-Object System.IO.MemoryStream; $png.Save($flux); , $flux.ToArray()
}

# Images non compressées pour les petites tailles (lues partout), PNG pour la plus grande.
function Get-Dib($image, [int]$n) {
    $droit = New-Object System.Windows.Media.Imaging.FormatConvertedBitmap $image, ([System.Windows.Media.PixelFormats]::Bgra32), $null, 0
    $pixels = New-Object byte[] ($n * $n * 4); $droit.CopyPixels($pixels, $n * 4, 0)
    $flux = New-Object System.IO.MemoryStream; $w = New-Object System.IO.BinaryWriter $flux
    $w.Write([int]40); $w.Write([int]$n); $w.Write([int]($n * 2)); $w.Write([int16]1); $w.Write([int16]32)
    foreach ($i in 1..6) { $w.Write([int]0) }
    for ($ligne = $n - 1; $ligne -ge 0; $ligne--) { $w.Write($pixels, $ligne * $n * 4, $n * 4) }
    $w.Write((New-Object byte[] ([Math]::Ceiling($n / 32) * 4 * $n)))
    $w.Flush(); , $flux.ToArray()
}

$images = foreach ($n in $tailles) { $i = New-Image $n; @{ N = $n; Image = $i; Octets = $(if ($n -eq 256) { Get-Png $i } else { Get-Dib $i $n }) } }
$dossier = Split-Path $Sortie; if (-not (Test-Path $dossier)) { New-Item -ItemType Directory $dossier | Out-Null }
$fichier = New-Object System.IO.BinaryWriter ([System.IO.File]::Create([System.IO.Path]::GetFullPath($Sortie)))
$fichier.Write([int16]0); $fichier.Write([int16]1); $fichier.Write([int16]$images.Count)
$position = 6 + 16 * $images.Count
foreach ($i in $images) {
    $cote = [byte]($i.N % 256)
    $fichier.Write($cote); $fichier.Write($cote); $fichier.Write([byte]0); $fichier.Write([byte]0); $fichier.Write([int16]1); $fichier.Write([int16]32)
    $fichier.Write([int]$i.Octets.Length); $fichier.Write([int]$position); $position += $i.Octets.Length
}
foreach ($i in $images) { $fichier.Write([byte[]]$i.Octets) }
$fichier.Close()

if ($Apercu) {
    $visuel = New-Object System.Windows.Media.DrawingVisual; $dc = $visuel.RenderOpen()
    $dc.DrawRectangle((New-Brush '#FFFFFF'), $null, (New-Object System.Windows.Rect 0, 0, 760, 150)); $dc.DrawRectangle((New-Brush '#1A212A'), $null, (New-Object System.Windows.Rect 0, 150, 760, 150))
    foreach ($fondY in 10, 160) { $px = 10; foreach ($i in $images | Where-Object { $_.N -le 128 }) { $dc.DrawImage($i.Image, (New-Object System.Windows.Rect $px, $fondY, $i.N, $i.N)); $px += $i.N + 14 } }
    $dc.Close()
    $planche = New-Object System.Windows.Media.Imaging.RenderTargetBitmap 760, 300, 96, 96, ([System.Windows.Media.PixelFormats]::Pbgra32); $planche.Render($visuel)
    [System.IO.File]::WriteAllBytes($Apercu, (Get-Png $planche))
}
Write-Output "Icône écrite : $((Get-Item $Sortie).Length) octets"
