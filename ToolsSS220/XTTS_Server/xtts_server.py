import os
import io
os.environ["COQUI_TOS_AGREED"] = "1"

import torch
import torchaudio  # <-- ВАЖНО: импорт ДО патча
# === ФИКС для PyTorch 2.6+ ===
# TTS 0.22.0 использует torch.load без weights_only=False,
# а в PyTorch 2.16 дефолт сменился на True. Патчим.
_original_torch_load = torch.load
def _patched_torch_load(*args, **kwargs):
    kwargs.setdefault('weights_only', False)
    return _original_torch_load(*args, **kwargs)
torch.load = _patched_torch_load
# =============================

# === Патч 2: читаем wav через soundfile, а не torchcodec ===
_original_ta_load = torchaudio.load
def _patched_ta_load(filepath, *args, **kwargs):
    import soundfile as sf
    data, samplerate = sf.read(filepath)
    tensor = torch.tensor(data)
    if tensor.ndim == 1:
        # Моно: (samples,) -> (1, samples)
        tensor = tensor.unsqueeze(0)
    else:
        # Стерео: (samples, channels) -> (channels, samples)
        tensor = tensor.permute(1, 0)
    return (tensor.float(), samplerate)  # <-- ВАЖНО: .float() конвертирует float64 в float32
torchaudio.load = _patched_ta_load
# ================================================
from flask import Flask, request
from TTS.api import TTS
from pydub import AudioSegment
import soundfile as sf

api = Flask(__name__)

host = "127.0.0.1"
port = 5005
voices_dir = "voices"
default_speaker = "default"
language = "ru"

device = "cuda" if torch.cuda.is_available() else "cpu"
print(f"Устройство: {device}")
if device == "cpu":
    print("!!! CUDA НЕ найден, будет медленно. Проверь torch в venv !!!")

print("Загрузка XTTSv2 (первый раз качает ~2 ГБ)...")
tts = TTS("tts_models/multilingual/multi-dataset/xtts_v2").to(device)
print("Модель готова!")

def get_wav_path(speaker_name):
    path = os.path.join(voices_dir, f"{speaker_name}.wav")
    if os.path.exists(path):
        return path
    print(f"Голос '{speaker_name}' не найден -> '{default_speaker}'")
    return os.path.join(voices_dir, f"{default_speaker}.wav")

@api.route('/tts/', methods=['GET'])
def process_tts():
    text = request.args.get('text')
    speaker = request.args.get('speaker') or default_speaker
    ext = request.args.get('ext', 'wav')
    print(f'Got request: text="{text}", speaker="{speaker}", ext="{ext}"')
    if not text:
        return "Missing text", 400
    wav_path = get_wav_path(speaker)
    try:
        wav = tts.tts(text=text, speaker_wav=wav_path, language=language)
        buf = io.BytesIO()
        sf.write(buf, wav, 24000, format='WAV')
        buf.seek(0)
        if ext == 'ogg':
            audio = AudioSegment.from_wav(buf)
            out = io.BytesIO()
            audio.export(out, format="ogg", bitrate="64k")
            return out.getvalue(), 200, {'Content-Type': 'audio/ogg'}
        return buf.getvalue(), 200, {'Content-Type': 'audio/wav'}
    except Exception as e:
        print(f"ОШИБКА: {e}")
        return "TTS Error", 500

if __name__ == '__main__':
    print(f"XTTS Server: http://{host}:{port}/tts/")
    api.run(host=host, port=port, debug=False)