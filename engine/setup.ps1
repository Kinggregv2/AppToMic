# Installs AppToMic's offline speech engine into this folder (engine\python, engine\models).
# Nothing is installed system-wide. Everything comes from the official sources:
#   Python 3.13 embeddable (python.org), packages from PyPI, Whisper large-v3 (Systran on Hugging Face).
#
#   powershell -ExecutionPolicy Bypass -File setup.ps1            speech to text (~5 GB)
#   powershell -ExecutionPolicy Bypass -File setup.ps1 -Extras    + translation model and voice packages (~4 GB more)
param([switch]$Extras)
$ErrorActionPreference = 'Stop'
$E = $PSScriptRoot
$py = "$E\python\python.exe"
$dl = "$E\downloads"
New-Item -ItemType Directory -Force "$E\python", $dl, "$E\models" | Out-Null

function Get-File($url, $out) {
    if (Test-Path $out) { return }
    Write-Host "Downloading $url"
    curl.exe -L --fail --retry 3 -o "$out.part" $url
    if ($LASTEXITCODE -ne 0) { throw "download failed: $url" }
    Move-Item "$out.part" $out
}

# 1. private Python with pip
if (-not (Test-Path $py)) {
    Get-File "https://www.python.org/ftp/python/3.13.17/python-3.13.17-embed-amd64.zip" "$dl\python-embed.zip"
    Expand-Archive -Force "$dl\python-embed.zip" "$E\python"
    $pth = (Get-ChildItem "$E\python\python3*._pth")[0].FullName
    (Get-Content $pth) -replace '^#\s*import site', 'import site' | Set-Content $pth -Encoding ascii
    Get-File "https://bootstrap.pypa.io/get-pip.py" "$dl\get-pip.py"
    & $py "$dl\get-pip.py" --no-warn-script-location
}

# 2. speech to text (GPU via CUDA libraries from NVIDIA's PyPI packages; falls back to the CPU)
& $py -m pip install --no-warn-script-location faster-whisper ctranslate2 nvidia-cublas-cu12 nvidia-cudnn-cu12

# 3. Whisper large-v3
$w = "$E\models\whisper-large-v3"; New-Item -ItemType Directory -Force $w | Out-Null
foreach ($f in 'config.json', 'preprocessor_config.json', 'tokenizer.json', 'vocabulary.json', 'model.bin') {
    Get-File "https://huggingface.co/Systran/faster-whisper-large-v3/resolve/main/$f" "$w\$f"
}

if ($Extras) {
    # translation: NLLB-200 3.3B (OpenNMT's CTranslate2 conversion)
    $n = "$E\models\nllb-200-3.3B"; New-Item -ItemType Directory -Force $n | Out-Null
    foreach ($f in 'config.json', 'generation_config.json', 'shared_vocabulary.json', 'special_tokens_map.json', 'tokenizer.json', 'tokenizer_config.json', 'model.bin') {
        Get-File "https://huggingface.co/OpenNMT/nllb-200-3.3B-ct2-int8/resolve/main/$f" "$n\$f"
    }
    # voices: Piper/MMS via sherpa-onnx and transformers; Japanese via Kokoro + misaki
    & $py -m pip install --no-warn-script-location "sherpa-onnx==1.13.8" uroman transformers scipy
    & $py -m pip install --no-warn-script-location torch --index-url https://download.pytorch.org/whl/cpu
    & $py -m pip install --no-warn-script-location --no-deps kokoro misaki
    & $py -m pip install --no-warn-script-location --only-binary=:all: loguru fugashi jaconv pyopenjtalk-plus
    & $py -m pip install --no-warn-script-location unidic-lite
    # misaki imports "mojimoji", which has no Windows build; this stand-in provides its two functions via jaconv
    @'
import jaconv


def zen_to_han(text, kana=True, digit=True, ascii=True):
    return jaconv.z2h(text, kana=kana, digit=digit, ascii=ascii)


def han_to_zen(text, kana=True, digit=True, ascii=True):
    return jaconv.h2z(text, kana=kana, digit=digit, ascii=ascii)
'@ | Set-Content "$E\python\Lib\site-packages\mojimoji.py" -Encoding utf8
}

Write-Host "Done. Start AppToMic and add Speech > Speech to text."
