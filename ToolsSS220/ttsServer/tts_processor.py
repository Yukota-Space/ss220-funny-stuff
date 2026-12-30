from io import BytesIO
from pathlib import Path
from threading import Lock

import soundfile
import torch


class TtsCreator:
    def __init__(self):
        self.device = torch.device("cpu")
        torch.set_num_threads(4)
        local_file = Path(__file__).with_name("model.pt")

        if not local_file.is_file():
            torch.hub.download_url_to_file(
                "https://models.silero.ai/models/tts/ru/v3_1_ru.pt",
                str(local_file),
            )

        self.model = torch.package.PackageImporter(str(local_file)).load_pickle("tts_models", "model")
        self.model.to(self.device)
        self.speakers = tuple(sorted(speaker for speaker in self.model.speakers if speaker != "random"))
        if not self.speakers:
            raise RuntimeError("The loaded model has no individual speakers")

        self.default_speaker = "aidar" if "aidar" in self.speakers else self.speakers[0]
        self.lock = Lock()

    def synthesize(self, text, speaker, encoding, ssml=False):
        if ssml:
            inputs = {"ssml_text": text}
        else:
            inputs = {"text": text}

        with self.lock, torch.inference_mode():
            waveform = self.model.apply_tts(speaker=speaker, sample_rate=24000, **inputs)
            waveform = waveform.detach().cpu().numpy()

        buffer = BytesIO()
        container, codec = ("WAV", "PCM_16") if encoding == "wav" else ("OGG", "VORBIS")
        soundfile.write(buffer, waveform, 24000, format=container, subtype=codec)
        return buffer.getvalue()
