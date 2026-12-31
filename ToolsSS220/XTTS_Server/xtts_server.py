import io
import logging
import os
from pathlib import Path

from flask import Flask, jsonify, request

from xtts_runtime import PhraseScheduler, QueueFull, VoiceCatalog, split_speech

MODEL = "tts_models/multilingual/multi-dataset/xtts_v2"
LANGUAGE = "ru"
PROFILE = f"{MODEL}|{LANGUAGE}|24000|vorbis64k|2|" + os.getenv("SS220_XTTS_MODEL_REVISION", "")


def create_app(render, voices_dir=None):
    app = Flask(__name__)
    app.config['MAX_CONTENT_LENGTH'] = 64 * 1024
    voices = VoiceCatalog(voices_dir or Path(__file__).with_name("voices"), PROFILE)
    phrases = PhraseScheduler()

    @app.get("/tts/voices")
    def catalog():
        available, revision = voices.snapshot()
        return jsonify(voices=sorted(available), revision=revision)

    @app.route("/tts/", methods=["GET", "POST"])
    def synthesize():
        if len(request.query_string) > app.config["MAX_CONTENT_LENGTH"]:
            return "Request too large", 413
        values = request.form if request.method == "POST" else request.args
        text = (values.get("text") or "").strip()
        speaker = values.get("speaker", "default")
        ext = values.get("ext", "wav")
        if not text or ext not in ("wav", "ogg"):
            return "Expected text and ext=wav or ogg", 400
        available, _ = voices.snapshot()
        voice = available.get(speaker)
        if voice is None:
            return "Unknown or unavailable speaker", 404

        try:
            audio = phrases.get((voice.digest, text, ext), lambda: render(text, voice.path, ext))
        except QueueFull:
            return "Speech queue full", 429, {"Retry-After": "2"}
        except Exception as exc:
            app.logger.error("Synthesis failed for speaker %s (%s)", speaker, type(exc).__name__)
            return "Synthesis failed", 500

        return audio, 200, {"Content-Type": f"audio/{ext}"}

    return app


def render_speech(text, path, ext, synthesize):
    import numpy as np
    import soundfile as sf
    from pydub import AudioSegment

    with io.BytesIO() as buffer:
        with sf.SoundFile(buffer, mode="w", samplerate=24000, channels=1, format="WAV") as output_wav:
            first = True
            for chunk in split_speech(text):
                if not first:
                    output_wav.write(np.zeros(1920, dtype=np.float32))
                waveform = synthesize(chunk, path)
                if len(waveform) == 0:
                    raise ValueError("Empty synthesis segment")
                output_wav.write(waveform)
                first = False

        if ext == "wav":
            return buffer.getvalue()
        buffer.seek(0)
        with io.BytesIO() as output:
            AudioSegment.from_wav(buffer).export(output, format="ogg", bitrate="64k")
            return output.getvalue()


def load_renderer():
    import soundfile as sf
    import torch
    import torchaudio

    # Coqui 0.22 loads its installed model as a full checkpoint.
    original_load = torch.load

    def load_checkpoint(*args, **kwargs):
        kwargs.setdefault("weights_only", False)
        return original_load(*args, **kwargs)

    def read_audio(filepath, *args, **kwargs):
        data, rate = sf.read(filepath, dtype="float32", always_2d=True)
        return torch.from_numpy(data.T), rate

    torch.load = load_checkpoint
    torchaudio.load = read_audio
    try:
        from TTS.api import TTS
        model = TTS(MODEL).to("cuda" if torch.cuda.is_available() else "cpu")
    finally:
        torch.load = original_load

    def synthesize_chunk(text, path):
        return model.tts(text=text, speaker_wav=str(path), language=LANGUAGE)

    def render(text, path, ext):
        return render_speech(text, path, ext, synthesize_chunk)

    return render


if __name__ == "__main__":
    # Werkzeug access logs include the GET query (the entire spoken phrase).
    logging.getLogger("werkzeug").setLevel(logging.WARNING)
    create_app(load_renderer()).run(host="127.0.0.1", port=5005, debug=False)
