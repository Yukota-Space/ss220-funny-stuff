import tempfile
import unittest
import wave
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
from threading import Event

from xtts_runtime import PhraseScheduler, QueueFull, VoiceCatalog
from xtts_server import create_app


def clip(path, sample):
    with wave.open(str(path), "wb") as wav:
        wav.setparams((1, 2, 16000, 0, "NONE", "not compressed"))
        wav.writeframes(bytes((sample, 0)) * 512)


class CatalogTests(unittest.TestCase):
    def test_only_complete_distinct_reference_files(self):
        with tempfile.TemporaryDirectory() as tmp:
            folder = Path(tmp)
            clip(folder / "default.wav", 1)
            clip(folder / "alias.wav", 1)
            clip(folder / "second.wav", 2)
            (folder / "broken.wav").write_bytes(b"RIFF")
            (folder / "cut.wav").write_bytes((folder / "second.wav").read_bytes()[:-28])
            catalog = VoiceCatalog(folder, "fixture", 0)
            voices, revision = catalog.snapshot()
            self.assertEqual(sorted(voices), ["default", "second"])
            self.assertEqual(catalog.snapshot()[1], revision)
            clip(folder / "second.wav", 3)
            (folder / "second.wav").touch()
            # A fresh instance simulates restarting the service after replacing a reference.
            self.assertNotEqual(VoiceCatalog(folder, "fixture").snapshot()[1], revision)

    def test_http_catalog_preview_and_unknown_voice(self):
        with tempfile.TemporaryDirectory() as tmp:
            folder = Path(tmp)
            clip(folder / "default.wav", 4)
            clip(folder / "guest.wav", 9)
            generated = []
            def render(text, path, ext):
                generated.append((text, path.stem, ext))
                return b"fake audio"

            http = create_app(render, tmp).test_client()
            catalog = http.get("/tts/voices").get_json()
            self.assertEqual(catalog["voices"], ["default", "guest"])
            self.assertEqual(len(catalog["revision"]), 64)
            for voice in ("missing", "../guest", ""):
                self.assertEqual(http.get("/tts/", query_string={"speaker": voice, "text": "hello"}).status_code, 404)
            for text, ext in (("", "ogg"), ("hi", "zip"), ("x" * 2001, "wav")):
                self.assertEqual(http.get("/tts/", query_string={"text": text, "ext": ext}).status_code, 400)
            for _ in range(3):
                r = http.get("/tts/", query_string={"speaker": "guest", "text": "hello", "ext": "ogg"})
                self.assertEqual((r.status_code, r.content_type, r.data), (200, "audio/ogg", b"fake audio"))
            self.assertEqual(generated, [("hello", "guest", "ogg")])

    def test_disk_references_in_this_checkout(self):
        voices, _ = VoiceCatalog(Path(__file__).with_name("voices"), "fixture").snapshot()
        self.assertIn("default", voices)
        self.assertEqual(set(voices), {p.stem for p in Path(__file__).with_name("voices").glob("*.wav")})


class SchedulerTests(unittest.TestCase):
    def test_shared_work_and_capacity(self):
        scheduler = PhraseScheduler(pending_limit=1)
        produced, started, release = [], Event(), Event()
        def render():
            produced.append(True)
            started.set()
            if not release.wait(5):
                raise TimeoutError()
            return b"audio"

        with ThreadPoolExecutor(12) as workers:
            tasks = [workers.submit(scheduler.get, "key", render) for _ in range(12)]
            try:
                self.assertTrue(started.wait(5))
                with self.assertRaises(QueueFull):
                    scheduler.get("new key", render)
            finally:
                release.set()
            self.assertEqual([task.result() for task in tasks], [b"audio"] * 12)
            self.assertEqual(len(produced), 1)

    def test_eviction_failure_and_retry(self):
        scheduler = PhraseScheduler(byte_limit=3, entry_limit=1)
        self.assertEqual(scheduler.get("a", lambda: b"one"), b"one")
        self.assertEqual(scheduler.get("b", lambda: b"two"), b"two")
        self.assertEqual(scheduler.get("a", lambda: b"new"), b"new")
        self.assertEqual(scheduler.get("big", lambda: b"large"), b"large")
        self.assertEqual(scheduler.get("big", lambda: b"again"), b"again")
        with self.assertRaises(ValueError):
            scheduler.get("bad", lambda: b"")
        self.assertEqual(scheduler.get("bad", lambda: b"ok"), b"ok")


if __name__ == "__main__":
    unittest.main()
