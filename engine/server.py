# Audio Nodes speech engine. Runs fully offline next to Audio Nodes and talks to it over stdin/stdout,
# one JSON object per line.
#
#   speech to text + language detection : Whisper large-v3 (faster-whisper / CTranslate2), on the GPU when possible
#   translation                         : NLLB-200 3.3B (CTranslate2, int8) on the CPU
#   text to speech                      : best voice per language (Piper via sherpa-onnx, Kokoro, or Meta MMS),
#                                         downloaded the first time a language is used
#
# Requests:  {"id": 1, "op": "stt", "pcm": <base64 int16 16 kHz mono>, "lang": "<NLLB key or empty>"}
#            {"id": 2, "op": "lid", "pcm": ...}
#            {"id": 3, "op": "translate", "text": "...", "src": "eng_Latn", "tgt": "deu_Latn"}
#            {"id": 4, "op": "tts", "text": "...", "lang": "deu_Latn"}
#            {"id": 5, "op": "preload", "what": "stt" | "translate"}
# Replies carry the same id. {"op": "log", "msg": ...} lines are status messages.
import base64, json, os, queue, re, sys, tarfile, threading, traceback, urllib.request

ROOT = os.path.dirname(os.path.abspath(__file__))
MODELS = os.path.join(ROOT, "models")
os.environ["HF_HOME"] = os.path.join(MODELS, "hf")          # keep downloaded voices inside the engine folder
os.environ["HF_HUB_DISABLE_TELEMETRY"] = "1"

# NVIDIA libraries installed by pip live in site-packages/nvidia/*/bin
_nv = os.path.join(ROOT, "python", "Lib", "site-packages", "nvidia")
if os.path.isdir(_nv):
    for sub in os.listdir(_nv):
        d = os.path.join(_nv, sub, "bin")
        if os.path.isdir(d):
            os.add_dll_directory(d)
            os.environ["PATH"] = d + os.pathsep + os.environ.get("PATH", "")

import numpy as np

_out = threading.Lock()
_stdout = sys.stdout
sys.stdout = sys.stderr   # libraries that print must not corrupt the reply stream


def send(obj):
    with _out:
        _stdout.write(json.dumps(obj, ensure_ascii=False) + "\n")
        _stdout.flush()


def log(msg):
    send({"op": "log", "msg": msg})


# ------------------------------------------------------------------ languages
LANGS = {}          # NLLB key -> (name, whisper code, voice source)
WHISPER_TO_KEY = {}
for line in open(os.path.join(ROOT, "languages.tsv"), encoding="utf-8"):
    if line.startswith("#") or not line.strip():
        continue
    p = line.rstrip("\n").split("\t")
    while len(p) < 4:
        p.append("")
    LANGS[p[0]] = (p[1], p[2], p[3])
    if p[2] and p[2] not in WHISPER_TO_KEY:
        WHISPER_TO_KEY[p[2]] = p[0]


def pcm_to_float(b64):
    return np.frombuffer(base64.b64decode(b64), dtype=np.int16).astype(np.float32) / 32768.0


# ------------------------------------------------------------------ speech to text
class Stt:
    model = None
    device = ""

    @classmethod
    def load(cls):
        if cls.model is not None:
            return
        from faster_whisper import WhisperModel
        path = os.path.join(MODELS, "whisper-large-v3")
        try:
            cls.model = WhisperModel(path, device="cuda", compute_type="float16")
            # run once so a broken GPU setup fails here, not mid-conversation
            segs, _ = cls.model.transcribe((np.random.randn(48000) * 0.01).astype(np.float32), language="en", beam_size=5)
            list(segs)
            cls.device = "GPU"
        except Exception as e:
            log("GPU not usable for speech to text (" + str(e).splitlines()[0] + "), using the CPU")
            cls.model = WhisperModel(path, device="cpu", compute_type="int8", cpu_threads=os.cpu_count() or 4)
            cls.device = "CPU"
        log("Speech to text ready on the " + cls.device)

    @classmethod
    def transcribe(cls, req):
        cls.load()
        audio = pcm_to_float(req["pcm"])
        lang = req.get("lang") or ""
        wl = LANGS[lang][1] if lang in LANGS and LANGS[lang][1] else None
        if req.get("fast"):   # live passes: quickest decoding
            segs, info = cls.model.transcribe(audio, language=wl, beam_size=1, vad_filter=True,
                                              without_timestamps=True, condition_on_previous_text=False)
        else:
            segs, info = cls.model.transcribe(audio, language=wl, beam_size=5, vad_filter=True,
                                              condition_on_previous_text=False)
        # skip segments Whisper itself rates as probably not speech (where it makes things up)
        text = " ".join(s.text.strip() for s in segs if not (s.no_speech_prob > 0.6 and s.avg_logprob < -1.0)).strip()
        key = lang if wl else WHISPER_TO_KEY.get(info.language, "")
        return {"text": text, "lang": key, "prob": round(float(info.language_probability), 3), "device": cls.device}

    @classmethod
    def detect(cls, req):
        cls.load()
        audio = pcm_to_float(req["pcm"])
        lang, prob, allp = cls.model.detect_language(audio)
        top = [[WHISPER_TO_KEY.get(l, l), round(float(p), 3)] for l, p in allp[:5]]
        return {"lang": WHISPER_TO_KEY.get(lang, ""), "whisper": lang, "prob": round(float(prob), 3), "top": top}


# ------------------------------------------------------------------ translation
class Mt:
    tr = None
    tok = None

    @classmethod
    def load(cls):
        if cls.tr is not None:
            return
        import ctranslate2, tokenizers
        path = os.path.join(MODELS, "nllb-200-3.3B")
        cls.tok = tokenizers.Tokenizer.from_file(os.path.join(path, "tokenizer.json"))
        cls.tr = ctranslate2.Translator(path, device="cpu", compute_type="int8", intra_threads=os.cpu_count() or 4)
        log("Translation ready on the CPU")

    @classmethod
    def translate(cls, req):
        cls.load()
        src, tgt, text = req.get("src") or "", req["tgt"], req["text"].strip()
        if tgt not in LANGS:
            raise ValueError("unknown target language " + tgt)
        if src == tgt or not text:
            return {"text": text}
        if src not in LANGS:
            src = "eng_Latn"
        # translate sentence by sentence so long input isn't cut off
        parts = [s for s in re.split(r"(?<=[.!?。！？])\s+", text) if s.strip()]
        batch = [[src] + cls.tok.encode(s, add_special_tokens=False).tokens + ["</s>"] for s in parts]
        res = cls.tr.translate_batch(batch, target_prefix=[[tgt]] * len(batch), beam_size=4,
                                     max_decoding_length=400, repetition_penalty=1.1)
        out = []
        for r in res:
            toks = [t for t in r.hypotheses[0] if t != tgt]
            out.append(cls.tok.decode([cls.tok.token_to_id(t) for t in toks], skip_special_tokens=True))
        return {"text": " ".join(out).strip()}


# ------------------------------------------------------------------ text to speech
class Tts:
    voices = {}         # NLLB key -> callable(text) -> (float32 samples, rate)
    lock = threading.Lock()
    release = None

    @classmethod
    def assets(cls):
        if cls.release is None:
            req = urllib.request.Request("https://api.github.com/repos/k2-fsa/sherpa-onnx/releases/tags/tts-models",
                                         headers={"User-Agent": "app-to-mic"})
            cls.release = json.load(urllib.request.urlopen(req, timeout=60))["assets"]
        return cls.release

    @staticmethod
    def fetch(url, dest_dir, label):
        os.makedirs(dest_dir, exist_ok=True)
        tmp = os.path.join(dest_dir, "download.tmp")
        log("Downloading voice: " + label)
        urllib.request.urlretrieve(url, tmp)
        return tmp

    @classmethod
    def piper_voice(cls, locale):
        rank = {"high": 4, "medium": 3, "low": 2, "x_low": 1}
        best = None
        for a in cls.assets():
            m = re.match(r"^vits-piper-([a-z]{2,3})_([A-Z]{2})-(.+)-(high|medium|low|x_low)\.tar\.bz2$", a["name"])
            if not m or m.group(1) != locale:
                continue
            if re.search(r"glados|turret", m.group(3)):      # novelty voices
                continue
            score = (rank[m.group(4)], a["size"])
            if best is None or score > best[0]:
                best = (score, a)
        if best is None:
            raise ValueError("no Piper voice for " + locale)
        a = best[1]
        name = a["name"][:-len(".tar.bz2")]
        folder = os.path.join(MODELS, "tts", name)
        if not os.path.isdir(folder):
            tmp = cls.fetch(a["browser_download_url"], os.path.join(MODELS, "tts"), name)
            with tarfile.open(tmp, "r:bz2") as t:
                t.extractall(os.path.join(MODELS, "tts"), filter="data")
            os.remove(tmp)
        import sherpa_onnx
        onnx = [f for f in os.listdir(folder) if f.endswith(".onnx")][0]
        cfg = sherpa_onnx.OfflineTtsConfig(model=sherpa_onnx.OfflineTtsModelConfig(
            vits=sherpa_onnx.OfflineTtsVitsModelConfig(model=os.path.join(folder, onnx),
                                                       tokens=os.path.join(folder, "tokens.txt"),
                                                       data_dir=os.path.join(folder, "espeak-ng-data")),
            num_threads=4, provider="cpu"))
        tts = sherpa_onnx.OfflineTts(cfg)

        def speak(text, speed):
            a = tts.generate(text, sid=0, speed=speed)
            return np.array(a.samples, dtype=np.float32), a.sample_rate
        return speak

    @classmethod
    def mms_voice(cls, iso):
        import torch
        from transformers import VitsModel, AutoTokenizer
        repo = "facebook/mms-tts-" + iso
        folder = os.path.join(MODELS, "tts", "mms-" + iso)
        if not os.path.isdir(folder):
            log("Downloading voice: " + repo)
            from huggingface_hub import snapshot_download
            snapshot_download(repo, local_dir=folder)
        model = VitsModel.from_pretrained(folder)
        tok = AutoTokenizer.from_pretrained(folder)
        roman = getattr(tok, "is_uroman", False)

        def speak(text, speed):
            if roman:
                import uroman
                text = uroman.Uroman().romanize_string(text)
            model.speaking_rate = speed
            with torch.no_grad():
                wav = model(**tok(text, return_tensors="pt")).waveform[0].numpy()
            return wav.astype(np.float32), model.config.sampling_rate
        return speak

    @classmethod
    def kokoro_voice(cls, lang):
        # Kokoro-82M (hexgrad) with misaki's Japanese pronunciation. Only the model is loaded:
        # the package's own pipeline imports its whole English toolkit, which isn't needed here.
        import importlib.util, types, torch
        spec = importlib.util.find_spec("kokoro")
        if "kokoro" not in sys.modules:
            pkg = types.ModuleType("kokoro"); pkg.__path__ = list(spec.submodule_search_locations); sys.modules["kokoro"] = pkg
        from kokoro.model import KModel
        from huggingface_hub import hf_hub_download
        from misaki import ja
        log("Downloading voice: Kokoro (Japanese)" if not os.path.isdir(os.path.join(MODELS, "hf")) else "Loading voice: Kokoro (Japanese)")
        model = KModel().eval()
        style = torch.load(hf_hub_download("hexgrad/Kokoro-82M", "voices/jf_alpha.pt"), weights_only=True)
        g2p = ja.JAG2P()

        def speak(text, speed):
            out = []
            for part in [s for s in re.split(r"(?<=[。！？!?])", text) if s.strip()]:
                ph = g2p(part)
                ph = ph if isinstance(ph, str) else ph[0]
                ph = ph[:500]
                with torch.no_grad():
                    a = model(ph, style[len(ph) - 1], speed)
                out.append((a.audio if hasattr(a, "audio") else a).numpy())
            return (np.concatenate(out) if out else np.zeros(1, np.float32)).astype(np.float32), 24000
        return speak

    @classmethod
    def voice(cls, key):
        with cls.lock:
            if key in cls.voices:
                return cls.voices[key]
            if key not in LANGS:
                raise ValueError("unknown language " + key)
            src = LANGS[key][2]
            if not src or src == "none":
                raise ValueError("no offline voice exists for " + LANGS[key][0])
            approx = src.endswith("~")
            kind, _, arg = src.rstrip("~").partition(":")
            if kind == "piper":
                v = cls.piper_voice(arg)
            elif kind == "kokoro":
                v = cls.kokoro_voice(arg)
            else:
                v = cls.mms_voice(arg)
            note = ""
            if approx:
                near = next((n for k, (n, w, s) in LANGS.items() if s == src.rstrip("~")), arg)
                note = " (no " + LANGS[key][0] + " voice exists; using the " + near + " voice)"
            cls.voices[key] = (v, note)
            log("Voice ready: " + LANGS[key][0] + note)
            return cls.voices[key]
    @classmethod
    def speak(cls, req):
        fn, note = cls.voice(req["lang"])
        samples, rate = fn(req["text"], float(req.get("speed", 1.0)))
        pcm = (np.clip(samples, -1, 1) * 32767).astype(np.int16)
        return {"rate": int(rate), "pcm": base64.b64encode(pcm.tobytes()).decode("ascii"), "note": note}


# ------------------------------------------------------------------ request loop
HANDLERS = {
    "stt": ("gpu", Stt.transcribe),
    "lid": ("gpu", Stt.detect),
    "translate": ("mt", Mt.translate),
    "tts": ("tts", Tts.speak),
}
queues = {name: queue.Queue() for name in ("gpu", "mt", "tts")}


def worker(q):
    while True:
        req = q.get()
        rid = req.get("id")
        try:
            if req["op"] == "preload":
                {"stt": Stt.load, "translate": Mt.load}[req["what"]]()
                send({"id": rid, "ok": True})
            else:
                r = HANDLERS[req["op"]][1](req)
                r["id"] = rid
                send(r)
        except Exception as e:
            traceback.print_exc()
            send({"id": rid, "error": str(e).splitlines()[0] if str(e) else type(e).__name__})


for q in queues.values():
    threading.Thread(target=worker, args=(q,), daemon=True).start()

send({"op": "ready", "langs": len(LANGS)})
for line in sys.stdin:
    line = line.strip().lstrip("\ufeff")
    if not line:
        continue
    try:
        req = json.loads(line)
    except Exception:
        continue
    op = req.get("op")
    if op == "preload":
        queues["gpu" if req.get("what") == "stt" else "mt"].put(req)
    elif op in HANDLERS:
        queues[HANDLERS[op][0]].put(req)
    elif op == "quit":
        break
