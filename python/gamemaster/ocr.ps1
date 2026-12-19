param(
    [Parameter(Mandatory = $true)][string]$Path,
    [string]$OutFile = ''
)

# Windows built-in OCR (Windows.Media.Ocr) for a PNG file.
# With -OutFile the JSON is written there as UTF-8 (avoids console code-page
# issues); otherwise it goes to stdout.

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8

function Write-JsonResult($value) {
    $json = $value | ConvertTo-Json -Depth 6 -Compress
    if ($OutFile) {
        [System.IO.File]::WriteAllText($OutFile, $json, (New-Object System.Text.UTF8Encoding($false)))
    }
    else {
        [Console]::Out.Write($json)
    }
}

try {
    Add-Type -AssemblyName System.Runtime.WindowsRuntime
    $null = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType = WindowsRuntime]
    $null = [Windows.Graphics.Imaging.BitmapDecoder, Windows.Foundation, ContentType = WindowsRuntime]
    $null = [Windows.Graphics.Imaging.SoftwareBitmap, Windows.Foundation, ContentType = WindowsRuntime]
    $null = [Windows.Storage.StorageFile, Windows.Storage, ContentType = WindowsRuntime]

    $asTaskGeneric = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
            $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and
            $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1'
        })[0]

    function Await($WinRtTask, $ResultType) {
        $asTask = $asTaskGeneric.MakeGenericMethod($ResultType)
        $netTask = $asTask.Invoke($null, @($WinRtTask))
        $netTask.Wait(-1) | Out-Null
        $netTask.Result
    }

    $file = Await ([Windows.Storage.StorageFile]::GetFileFromPathAsync($Path)) ([Windows.Storage.StorageFile])
    $stream = Await ($file.OpenAsync([Windows.Storage.FileAccessMode]::Read)) ([Windows.Storage.Streams.IRandomAccessStream])
    $decoder = Await ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
    $bitmap = Await ($decoder.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])

    $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages()
    if ($null -eq $engine) {
        throw "No OCR engine is installed for the current user's languages"
    }
    $result = Await ($engine.RecognizeAsync($bitmap)) ([Windows.Media.Ocr.OcrResult])

    $lines = @()
    foreach ($line in $result.Lines) {
        $first = $line.Words | Select-Object -First 1
        $rect = $first.BoundingRect
        $lines += [ordered]@{
            text   = $line.Text
            x      = [int]$rect.X
            y      = [int]$rect.Y
            width  = [int]$rect.Width
            height = [int]$rect.Height
        }
    }
    Write-JsonResult ([ordered]@{
            engine = $engine.RecognizerLanguage.DisplayName
            text   = $result.Text
            lines  = $lines
        })
}
catch {
    Write-JsonResult ([ordered]@{ error = $_.Exception.Message })
    exit 2
}
