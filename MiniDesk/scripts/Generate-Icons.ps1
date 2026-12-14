# Original MiniDesk geometry, rendered with Windows GDI+; no downloaded assets.
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Drawing
$iconRoot=[IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../assets/icons'))
New-Item -ItemType Directory -Force -Path $iconRoot | Out-Null
$svg='<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 256 256"><rect x="24" y="28" width="164" height="140" rx="20" fill="#1D4ED8"/><rect x="64" y="76" width="168" height="148" rx="20" fill="#2563EB" stroke="#93C5FD" stroke-width="4"/><path d="M66 112h164" stroke="#BFDBFE" stroke-width="4"/><path d="M40 62h128" stroke="#60A5FA" stroke-width="4" stroke-linecap="round"/></svg>'
[IO.File]::WriteAllText((Join-Path $iconRoot 'minidesk.svg'),$svg,[Text.UTF8Encoding]::new($false))
function RoundedPath([single]$x,[single]$y,[single]$w,[single]$h,[single]$r){
 $path=New-Object Drawing.Drawing2D.GraphicsPath; $d=2*$r
 $path.AddArc($x,$y,$d,$d,180,90);$path.AddArc($x+$w-$d,$y,$d,$d,270,90);$path.AddArc($x+$w-$d,$y+$h-$d,$d,$d,0,90);$path.AddArc($x,$y+$h-$d,$d,$d,90,90);$path.CloseFigure();return ,$path
}
function RenderIcon([int]$size,[string]$status){
 $bitmap=New-Object Drawing.Bitmap($size,$size,[Drawing.Imaging.PixelFormat]::Format32bppArgb)
 $g=[Drawing.Graphics]::FromImage($bitmap);$g.SmoothingMode=[Drawing.Drawing2D.SmoothingMode]::AntiAlias;$g.Clear([Drawing.Color]::Transparent);$g.ScaleTransform($size/256.0,$size/256.0)
 $rear=RoundedPath 24 28 164 140 20;$front=RoundedPath 64 76 168 148 20
 $rearBrush=New-Object Drawing.SolidBrush([Drawing.ColorTranslator]::FromHtml('#1D4ED8'));$frontBrush=New-Object Drawing.SolidBrush([Drawing.ColorTranslator]::FromHtml('#2563EB'))
 $outline=New-Object Drawing.Pen([Drawing.ColorTranslator]::FromHtml('#93C5FD'),$(if($size -le 24){12}else{4}))
 try {
 $g.FillPath($rearBrush,$rear);$g.FillPath($frontBrush,$front);$g.DrawPath($outline,$front)
 $line=New-Object Drawing.Pen([Drawing.ColorTranslator]::FromHtml('#BFDBFE'),$(if($size -le 24){256.0/$size}else{4}))
 try{$g.DrawLine($line,66,112,230,112);if($size -gt 24){$g.DrawLine($line,40,62,168,62)}}finally{$line.Dispose()}
 if($status -ne 'idle'){
 $statusColor=switch($status){'connected'{'#16A34A'}'error'{'#DC2626'}default{'#F59E0B'}}
 $badge=New-Object Drawing.SolidBrush([Drawing.ColorTranslator]::FromHtml($statusColor));$badgeBorder=New-Object Drawing.Pen([Drawing.Color]::White,12)
 try{$g.FillEllipse($badge,160,160,80,80);$g.DrawEllipse($badgeBorder,160,160,80,80)}finally{$badge.Dispose();$badgeBorder.Dispose()}
 }
 }finally{$g.Dispose();$rear.Dispose();$front.Dispose();$rearBrush.Dispose();$frontBrush.Dispose();$outline.Dispose()}
 return ,$bitmap
}
function WriteIco([string]$path,[string]$status,[int[]]$sizes){
 $images=@();foreach($size in $sizes){$bitmap=RenderIcon $size $status;$stream=New-Object IO.MemoryStream;try{$bitmap.Save($stream,[Drawing.Imaging.ImageFormat]::Png);$images+=,[byte[]]$stream.ToArray();if($status -eq 'idle'){$bitmap.Save((Join-Path $iconRoot "minidesk-$size.png"),[Drawing.Imaging.ImageFormat]::Png)}}finally{$bitmap.Dispose();$stream.Dispose()}}
 $file=[IO.File]::Create($path);$writer=New-Object IO.BinaryWriter($file)
 try{$writer.Write([uint16]0);$writer.Write([uint16]1);$writer.Write([uint16]$sizes.Length);$offset=6+16*$sizes.Length
 for($i=0;$i -lt $sizes.Length;$i++){$dim=if($sizes[$i] -eq 256){0}else{$sizes[$i]};$writer.Write([byte]$dim);$writer.Write([byte]$dim);$writer.Write([byte]0);$writer.Write([byte]0);$writer.Write([uint16]1);$writer.Write([uint16]32);$writer.Write([uint32]$images[$i].Length);$writer.Write([uint32]$offset);$offset+=$images[$i].Length}
 foreach($bytes in $images){$writer.Write([byte[]]$bytes)}
 }finally{$writer.Dispose();$file.Dispose()}
}
WriteIco (Join-Path $iconRoot 'minidesk.ico') 'idle' @(16,24,32,48,64,128,256)
foreach($state in @('idle','connecting','connected','error')){WriteIco (Join-Path $iconRoot "minidesk-tray-$state.ico") $state @(16,24,32,48)}
Write-Output 'Generated SVG, seven PNG sizes, seven-layer ICO and four status ICOs.'
