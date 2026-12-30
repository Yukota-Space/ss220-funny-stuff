import base64

from flask import Flask, Response, jsonify, request

from tts_processor import TtsCreator


def create_app(synthesizer):
    api = Flask(__name__)
    api.config["MAX_CONTENT_LENGTH"] = 16_384

    @api.get("/tts/voices")
    def list_voices():
        return jsonify(voices=list(synthesizer.speakers))

    @api.route("/tts/", methods=["GET", "POST"])
    def process_tts():
        options = request.get_json(silent=True) if request.method == "POST" else request.args
        if not hasattr(options, "get"):
            return jsonify(error="Expected a JSON object"), 400

        text = options.get("text")
        speaker = options.get("speaker") or synthesizer.default_speaker
        encoding = options.get("format", options.get("ext", "wav"))
        ssml = options.get("ssml", False) is True

        if not isinstance(text, str) or not text.strip() or len(text) > 4000:
            return jsonify(error="Expected a non-empty text of at most 4000 characters"), 400
        if not isinstance(speaker, str) or speaker not in synthesizer.speakers:
            return jsonify(error="Speaker is unavailable"), 404
        if encoding not in ("wav", "ogg"):
            return jsonify(error="Unsupported output format"), 400

        try:
            audio = synthesizer.synthesize(text, speaker, encoding, ssml)
        except (ValueError, AssertionError):
            return jsonify(error="The model could not speak the supplied text"), 422
        except RuntimeError as error:
            api.logger.warning("TTS synthesis failed for %s (%s)", speaker, type(error).__name__)
            return jsonify(error="The synthesis backend is unavailable"), 503

        if request.method == "POST":
            return jsonify(results=[{"audio": base64.b64encode(audio).decode("ascii")}])

        mimetype = "audio/ogg" if encoding == "ogg" else "audio/wav"
        return Response(audio, mimetype=mimetype)

    return api


if __name__ == "__main__":
    host, port = "127.0.0.1", 5005
    print(f'TTS URL: "http://{host}:{port}/tts/"')
    create_app(TtsCreator()).run(host=host, port=port)
