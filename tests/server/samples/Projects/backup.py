"""Copy what changed since yesterday."""
from pathlib import Path
import shutil
import time

SOURCE = Path("/home/shared")
TARGET = Path("/mnt/backup")
DAY = 24 * 60 * 60


def changed(folder: Path):
    limit = time.time() - DAY
    for file in folder.rglob("*"):
        if file.is_file() and file.stat().st_mtime > limit:
            yield file


if __name__ == "__main__":
    for file in changed(SOURCE):
        target = TARGET / file.relative_to(SOURCE)
        target.parent.mkdir(parents=True, exist_ok=True)
        shutil.copy2(file, target)
        print("copied", file)
