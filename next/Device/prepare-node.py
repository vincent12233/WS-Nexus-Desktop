"""Extract the Windows runtime and full license from an official Node.js LTS ZIP.

Download https://nodejs.org/dist/v24.24.0/node-v24.24.0-win-x64.zip separately.
Checksums are pinned from https://nodejs.org/dist/v24.24.0/SHASUMS256.txt.
This step is offline and never executes a downloaded file.
"""
import argparse
import hashlib
from pathlib import Path
import shutil
from zipfile import ZipFile

ARCHIVE = 'node-v24.24.0-win-x64'
SHA256 = '97cde0e6f2bfc44422cdb37ea507ca06f257b8bd70852ee532d44684e46561fc'


def prepare(archive, output):
    with archive.open('rb') as stream:
        digest = hashlib.sha256()
        while chunk := stream.read(1024 * 1024):
            digest.update(chunk)
        if digest.hexdigest() != SHA256:
            raise SystemExit(f'压缩包校验不符，请检查官方文件 {ARCHIVE}.zip')
        with ZipFile(stream) as bundle:
            output.mkdir(parents=True, exist_ok=True)
            for source, name in [('node.exe', 'node.exe'), ('LICENSE', 'NODE-LICENSE.txt')]:
                with bundle.open(f'{ARCHIVE}/{source}') as src, (output / name).open('wb') as dest:
                    shutil.copyfileobj(src, dest)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('archive', type=Path)
    parser.add_argument('output', type=Path)
    args = parser.parse_args()
    prepare(args.archive, args.output)
    print(f'-p:DeviceNode="{args.output.resolve()}"')
