#!/usr/bin/env python3
"""Prints the pictures of a folder, reduced, as base64 into the log of a CI run
(for where the run's artifacts cannot be fetched but its log can)."""
import base64
import io
import pathlib
import sys

from PIL import Image

for path in sorted(pathlib.Path(sys.argv[1]).glob("*.png")):
    image = Image.open(path).convert("RGB")
    image.thumbnail((720, 720))
    data = io.BytesIO()
    image.save(data, "JPEG", quality=60)
    print(f"PICTURE {path.stem} {base64.b64encode(data.getvalue()).decode()}")
