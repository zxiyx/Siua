import json
import sys

from faster_whisper import WhisperModel


def main():
    audio_path, model_directory = sys.argv[1], sys.argv[2]
    model = WhisperModel(model_directory, device="cpu", compute_type="int8")
    segments, info = model.transcribe(audio_path, beam_size=1, vad_filter=True)
    text = " ".join(segment.text.strip() for segment in segments if segment.text.strip())
    print(json.dumps({
        "text": text,
        "language": info.language,
        "duration": info.duration,
    }, ensure_ascii=False))


if __name__ == "__main__":
    main()
