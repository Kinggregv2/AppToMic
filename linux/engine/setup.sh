#!/usr/bin/env bash
# Installs AudioNodes's offline speech engine into ~/.local/share/AudioNodes/engine (its own Python environment
# and models). Nothing is installed system-wide. Everything comes from the official sources:
# packages from PyPI, Whisper large-v3 (Systran on Hugging Face).
#
#   ./setup.sh            speech to text (~5 GB)
#   ./setup.sh --extras   + translation model and voice packages (~4 GB more)
#
# Needs python (or uv) and curl.   Arch: python curl    Debian: python3-venv curl    Fedora: python3 curl
# macOS: python3 (comes with the Xcode command line tools, or: brew install python); curl is built in.
# With "uv" installed a private Python 3.13 is used, which the speech packages are
# certain to support; otherwise the system's Python is used.
set -euo pipefail

HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
E="${APPTOMIC_ENGINE:-${XDG_DATA_HOME:-$HOME/.local/share}/AudioNodes/engine}"
EXTRAS=0
[ "${1:-}" = "--extras" ] && EXTRAS=1

mkdir -p "$E/models"
cp -f "$HERE/server.py" "$HERE/languages.tsv" "$E/"
PY="$E/venv/bin/python"

get() {   # get <url> <file>
    [ -f "$2" ] && return 0
    echo "Downloading $1"
    curl -L --fail --retry 3 -C - -o "$2.part" "$1"
    mv "$2.part" "$2"
}

# 1. private Python environment
if [ ! -x "$PY" ]; then
    if command -v uv >/dev/null 2>&1; then uv venv --python 3.13 --seed "$E/venv"
    else python3 -m venv "$E/venv"; fi
fi
pip() { "$PY" -m pip install --disable-pip-version-check "$@"; }

# 2. speech to text (GPU via NVIDIA's CUDA libraries from PyPI; falls back to the CPU)
if [ "$(uname)" = "Darwin" ]; then
    pip faster-whisper ctranslate2          # macOS: no NVIDIA cards; runs on the CPU
else
    pip faster-whisper ctranslate2 nvidia-cublas-cu12 nvidia-cudnn-cu12
fi

# 3. Whisper large-v3
W="$E/models/whisper-large-v3"; mkdir -p "$W"
for f in config.json preprocessor_config.json tokenizer.json vocabulary.json model.bin; do
    get "https://huggingface.co/Systran/faster-whisper-large-v3/resolve/main/$f" "$W/$f"
done

if [ "$EXTRAS" = 1 ]; then
    # translation: NLLB-200 3.3B (OpenNMT's CTranslate2 conversion)
    N="$E/models/nllb-200-3.3B"; mkdir -p "$N"
    for f in config.json generation_config.json shared_vocabulary.json special_tokens_map.json tokenizer.json tokenizer_config.json model.bin; do
        get "https://huggingface.co/OpenNMT/nllb-200-3.3B-ct2-int8/resolve/main/$f" "$N/$f"
    done
    # voices: Piper/MMS via sherpa-onnx and transformers; Japanese via Kokoro + misaki
    pip "sherpa-onnx==1.13.8" uroman transformers scipy
    pip torch --index-url https://download.pytorch.org/whl/cpu
    pip --no-deps kokoro misaki
    pip --only-binary=:all: loguru fugashi jaconv pyopenjtalk-plus
    pip unidic-lite
    # misaki imports "mojimoji"; this stand-in provides its two functions via jaconv (no compiler needed)
    SITE="$("$PY" -c 'import sysconfig; print(sysconfig.get_paths()["purelib"])')"
    cat > "$SITE/mojimoji.py" <<'EOF'
import jaconv


def zen_to_han(text, kana=True, digit=True, ascii=True):
    return jaconv.z2h(text, kana=kana, digit=digit, ascii=ascii)


def han_to_zen(text, kana=True, digit=True, ascii=True):
    return jaconv.h2z(text, kana=kana, digit=digit, ascii=ascii)
EOF
fi

echo "Done. Start AudioNodes and add Speech > Speech to text."
