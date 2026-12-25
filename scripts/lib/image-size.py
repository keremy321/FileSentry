"""Prints the size of an image in bytes: of all its layers, and of the application in /app.

Docker stores layers compressed or uncompressed, depending on its storage driver. So each layer is
compressed again in the same way. The result is comparable between machines and about 4% below the
real download.

Usage: python3 -I scripts/lib/image-size.py <image>
"""

import gzip
import subprocess
import sys
import tarfile
import zlib


def compressed_size(stream):
    compressor = zlib.compressobj(6)
    size = 0
    while chunk := stream.read(1 << 20):
        size += len(compressor.compress(chunk))
    return size + len(compressor.flush())


def layers_size(image):
    size = 0
    with subprocess.Popen(["docker", "image", "save", image], stdout=subprocess.PIPE) as save:
        with tarfile.open(fileobj=save.stdout, mode="r|") as archive:
            for member in archive:
                if not member.isfile():
                    continue
                # A stream cannot seek back, so the two magic bytes are read through a buffer.
                with archive.extractfile(member) as blob:
                    if blob.peek(2)[:2] == b"\x1f\x8b":
                        with gzip.GzipFile(fileobj=blob) as layer:
                            size += compressed_size(layer)
                    else:
                        size += compressed_size(blob)
    if save.returncode != 0:
        sys.exit(f"'{image}' cannot be read.")
    return size


def application_size(image):
    create = ["docker", "container", "create", image]
    container = subprocess.run(create, check=True, stdout=subprocess.PIPE, text=True).stdout.strip()
    try:
        copy = ["docker", "container", "cp", f"{container}:/app", "-"]
        with subprocess.Popen(copy, stdout=subprocess.PIPE) as process:
            size = compressed_size(process.stdout)
        if process.returncode != 0:
            sys.exit(f"'{image}' has no /app directory.")
        return size
    finally:
        subprocess.run(["docker", "container", "rm", container], check=True, stdout=subprocess.DEVNULL)


if len(sys.argv) != 2:
    sys.exit(__doc__)
print(layers_size(sys.argv[1]), application_size(sys.argv[1]))
