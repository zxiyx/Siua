import sys

from faster_whisper import WhisperModel
from huggingface_hub import snapshot_download


def main():
    action, model_directory = sys.argv[1], sys.argv[2]
    if action == "download":
        snapshot_download(
            repo_id="mobiuslabsgmbh/faster-whisper-large-v3-turbo",
            local_dir=model_directory,
            local_dir_use_symlinks=False,
        )
    elif action == "verify":
        WhisperModel(model_directory, device="cpu", compute_type="int8")
        print("Whisper ready")
    else:
        raise ValueError(action)


if __name__ == "__main__":
    main()
