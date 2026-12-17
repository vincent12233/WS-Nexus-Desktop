"""Build a self-signed test installer on Linux from an unsigned Windows package."""
import argparse
import hashlib
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET
import zipfile

root = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(root / 'next/tests'))
import windows_package as package


def run(*args):
    subprocess.run(args, check=True)


def digest(file):
    with file.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def build(source, target, rc, work):
    version = ET.parse(root / 'next/Directory.Build.props').findtext('.//Version')
    name = f'WS-Nexus-{version}-rc.{rc}-Windows-x64'
    package.main(source)
    payload = work / 'app'
    with zipfile.ZipFile(source) as archive:
        deps = json.loads(archive.read('Nexus.Windows.deps.json'))
        package.require(f'Nexus.Windows/{version}' in deps['libraries'], '输入包与源码版本不符')
        archive.extractall(payload)

    key, cert = work / 'test.key', work / 'test.pem'
    run('openssl', 'req', '-x509', '-newkey', 'rsa:3072', '-nodes', '-sha256', '-days', '90',
        '-subj', '/CN=WS Nexus TEST ONLY - Self-signed preview',
        '-addext', 'basicConstraints=critical,CA:FALSE', '-addext', 'keyUsage=critical,digitalSignature',
        '-addext', 'extendedKeyUsage=codeSigning', '-keyout', key, '-out', cert)

    def sign(file, output):
        package.require(not package.PE(file.name, file.read_bytes()).directory(4), '拒绝替换已有签名')
        run('osslsigncode', 'sign', '-h', 'sha256', '-certs', cert, '-key', key,
            '-n', name + ' TEST ONLY', '-in', file, '-out', output)
        run('osslsigncode', 'verify', '-CAfile', cert, '-in', output)

    changed = {}
    for binary in ('Nexus.Windows.exe', 'Nexus.Windows.dll', 'Nexus.Core.dll'):
        file = payload / binary
        signed = work / binary
        sign(file, signed)
        signed.replace(file)
        changed[binary] = digest(file).upper()
    index = payload / 'Nexus.files.sha256'
    rows = [line.split('  ', 1) for line in index.read_text('utf-8-sig').splitlines()]
    index.write_text(''.join(f'{changed.get(path, old)}  {path}\n' for old, path in rows), 'utf-8-sig')
    package.main(payload)

    raw = work / 'installer.exe'
    run('makensis', '-V2', '-WX', f'-DVERSION={version}', f'-DRC={rc}', f'-DPAYLOAD={payload}',
        f'-DOUTPUT={raw}', root / 'scripts/windows-preview.nsi')
    assets = work / 'assets'
    assets.mkdir()
    setup, archive = assets / (name + '-Setup.exe'), assets / (name + '.zip')
    sign(raw, setup)
    with zipfile.ZipFile(archive, 'x', zipfile.ZIP_DEFLATED) as output:
        for file in sorted(payload.rglob('*')):
            if file.is_file():
                output.write(file, file.relative_to(payload))
    package.main(archive)
    (assets / 'SHA256SUMS.txt').write_text(''.join(f'{digest(f)}  {f.name}\n' for f in (setup, archive)))
    assets.rename(target)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('package', type=Path)
    parser.add_argument('out', type=Path)
    parser.add_argument('--rc', type=int, default=1)
    args = parser.parse_args()
    if args.out.exists() or not 1 <= args.rc <= 65535:
        parser.error('请指定新输出目录和有效的预发布序号')
    with tempfile.TemporaryDirectory(dir=args.out.resolve().parent) as folder:
        build(args.package, args.out, args.rc, Path(folder))
