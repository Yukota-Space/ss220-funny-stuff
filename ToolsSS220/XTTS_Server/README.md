# Local XTTS for SS220

The server's NTTS provider sends a phrase to the loopback service, not to each listener. Run `xtts_server.py` in the existing Coqui/Flask environment. A provisioned XTTS-v2 model and FFmpeg are required for real synthesis. The Flask fixture tests do not download or load the model.

- `GET /tts/voices` returns `{"voices":[...],"revision":"..."}`. Speaker IDs are stems of distinct, readable PCM WAV references under the script's `voices/` directory. Unknown speakers return 404 instead of borrowing the default voice.
- `GET /tts/?speaker=default&text=hello&ext=ogg` produces audio. The service binds only to `127.0.0.1:5005`. A full queue returns 429; failed renders are not cached.
- The game handles durable audio storage in `<server data>/tts_cache/ntts/`. Keep the same server data directory when restarting. `tts.cache.disk_enabled=true` enables it and `tts.cache.max_disk_mb` defaults to 256. A cap of 0 trims existing entries and disables storage. The cache contains **playable audio of spoken phrases**; do not include it when redistributing a server build.
- Replacing a reference changes the published revision and invalidates old game-side keys after catalog refresh. On changing model weights in place, change `SS220_XTTS_MODEL_REVISION` when starting the service. Obsolete cache entries age out normally.
- The local model accepts one active inference call at a time; matching requests share the result. There are at most 16 distinct pending phrases and a 16 MiB / 256-entry raw-response cache. The game also bounds its per-provider RAM cache to 32 MiB and the provider's configured number of entries.

From this directory: `python -B -m unittest -v test_xtts_runtime` runs the catalog, Flask request, queue and cache tests with generated fixtures.

### Long messages

Game TTS limits default to disabled ("tts.max_char_message" and "tts.max_char_announce_message" = 0). The game's own chat limits still apply. Local XTTS accepts GET and POST form requests to /tts/; long phrases are synthesized in bounded segments and returned as one audio clip. Requests retain a 64 KiB transport limit and the existing queue/audio-cache bounds.
