"""Dependency-free catalog and request scheduling for the local XTTS service."""

import hashlib
import re
import wave
from collections import OrderedDict
from concurrent.futures import Future
from dataclasses import dataclass
from pathlib import Path
from threading import Lock
from time import monotonic


@dataclass(frozen=True)
class Voice:
    path: Path
    digest: str


def read_voice(path):
    # The supplied reference clips are PCM WAV. Check the actual last frame as
    # well as the header: a truncated download should not become a menu entry.
    with wave.open(str(path), "rb") as wav:
        if (wav.getcomptype() != "NONE" or wav.getnchannels() not in (1, 2)
                or wav.getframerate() < 8000 or wav.getnframes() < 1):
            return None
        wav.setpos(wav.getnframes() - 1)
        if len(wav.readframes(1)) != wav.getsampwidth() * wav.getnchannels():
            return None

    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(128 * 1024), b""):
            digest.update(chunk)
    return Voice(path, digest.hexdigest())


class VoiceCatalog:
    def __init__(self, directory, profile, refresh_seconds=3):
        self.directory = Path(directory)
        self.profile = profile
        self.refresh_seconds = refresh_seconds
        self._next_refresh = 0
        self._files = {}
        self._voices = {}
        self._revision = ""
        self._lock = Lock()

    def snapshot(self):
        with self._lock:
            if monotonic() < self._next_refresh:
                return self._voices, self._revision

            files = {}
            voices = {}
            hashes = set()
            for path in sorted(self.directory.glob("*.wav"),
                               key=lambda p: (p.stem != "default", p.stem)):
                if not re.fullmatch(r"[A-Za-z0-9_-]{1,96}", path.stem) or path.is_symlink():
                    continue
                try:
                    stat = path.stat()
                    if not path.is_file() or stat.st_size > 128 * 1024 * 1024:
                        continue
                    stamp = stat.st_size, stat.st_mtime_ns
                    old = self._files.get(path)
                    voice = old[1] if old and old[0] == stamp else read_voice(path)
                    files[path] = stamp, voice
                except (EOFError, OSError, wave.Error):
                    continue
                if voice and voice.digest not in hashes:
                    hashes.add(voice.digest)
                    voices[path.stem] = voice

            revision = hashlib.sha256(self.profile.encode("utf-8"))
            for name, voice in sorted(voices.items()):
                revision.update(b"\0" + name.encode("ascii") + b":" + voice.digest.encode("ascii"))
            self._revision = revision.hexdigest()
            self._voices = voices
            self._files = files
            self._next_refresh = monotonic() + self.refresh_seconds
            return self._voices, self._revision


def split_speech(text, limit=150):
    """Split long utterances without dropping words or punctuation."""
    if limit < 1:
        raise ValueError("Speech chunk size must be positive")

    start = 0
    while start < len(text):
        end = min(start + limit, len(text))
        if end < len(text):
            sentence = max(text.rfind(mark, start, end) for mark in ".!?;…")
            if sentence >= start + limit // 2:
                end = sentence + 1
            else:
                whitespace = next((i for i in range(end - 1, start, -1) if text[i].isspace()), -1)
                if whitespace > start:
                    end = whitespace + 1

        chunk = text[start:end].strip()
        if chunk:
            yield chunk
        start = end


class QueueFull(Exception):
    pass


class PhraseScheduler:
    """Coalesce identical requests and give the inference model one caller at a time."""

    def __init__(self, byte_limit=16 * 1024 * 1024, pending_limit=16, entry_limit=256):
        self.byte_limit = byte_limit
        self.entry_limit = entry_limit
        self.pending_limit = pending_limit
        self._bytes = 0
        self._cached = OrderedDict()
        self._inflight = {}
        self._lock = Lock()
        self._model = Lock()

    def get(self, key, render):
        with self._lock:
            if key in self._cached:
                self._cached.move_to_end(key)
                return self._cached[key]

            pending = self._inflight.get(key)
            if pending is None:
                if len(self._inflight) >= self.pending_limit:
                    raise QueueFull
                pending = self._inflight[key] = Future()
                owner = True
            else:
                owner = False

        if not owner:
            return pending.result()

        try:
            with self._model:
                audio = render()
            if not audio:
                raise ValueError("Empty synthesis result")
            with self._lock:
                if len(audio) <= self.byte_limit and self.entry_limit > 0:
                    self._cached[key] = audio
                    self._bytes += len(audio)
                    while self._bytes > self.byte_limit or len(self._cached) > self.entry_limit:
                        self._bytes -= len(self._cached.popitem(last=False)[1])
                pending.set_result(audio)
                del self._inflight[key]
            return audio
        except BaseException as exc:
            with self._lock:
                pending.set_exception(exc)
                del self._inflight[key]
            raise
