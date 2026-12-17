"""Attach validated builds to a preview draft. Never publish a release."""
import hashlib
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import zipfile
from pathlib import Path

REPO = os.environ["GITHUB_REPOSITORY"]


def get(path):
    return json.loads(subprocess.check_output(["gh", "api", f"repos/{REPO}/{path}"]))


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def fetch(target, archive, destination, commit=None):
    artifact = get("actions/artifacts/" + str(int(os.environ[target])))
    run = get("actions/runs/" + str(artifact["workflow_run"]["id"]))
    if (run["path"] != ".github/workflows/packages.yml" or run["head_branch"] != "main"
            or run["event"] != "workflow_dispatch" or run["head_repository"]["full_name"] != REPO):
        raise ValueError("Unexpected build source")
    if commit and (run["head_sha"] != commit or run["conclusion"] != "success"):
        raise ValueError("Expected a successful build of the tagged commit")
    sources = ["next/Core", "next/ui", "next/Device", "tools/WsLogin", "next/Directory.Build.props"]
    if target == "WINDOWS":
        sources += ["next/Windows", "Assets", "GroupPipeProtocol.cs", "app.manifest", "scripts/windows-package.ps1"]
    else:
        sources += ["next/Mac", "next/Bridge", "scripts/macos-package.sh"]
    subprocess.run(["git", "diff", "--exit-code", "--stat", run["head_sha"], "HEAD", "--", *sources, ":(exclude)**/*.md"], check=True)
    with archive.open("wb") as stream:
        subprocess.run(["gh", "api", f"repos/{REPO}/actions/artifacts/{artifact['id']}/zip"], stdout=stream, check=True)
    if "sha256:" + digest(archive) != artifact["digest"]:
        raise ValueError("Artifact digest mismatch")
    with zipfile.ZipFile(archive) as bundle:
        if bundle.namelist() != [destination.name]:
            raise ValueError("Expected a single matching package")
        with bundle.open(destination.name) as src, destination.open("xb") as out:
            shutil.copyfileobj(src, out)


def main():
    version = json.loads(Path("next/ui/package.json").read_text())["version"]
    path = "releases/" + str(int(os.environ["DRAFT"]))
    tag = get(path)["tag_name"]
    windows_rc = sys.argv[1:] == ["--windows-rc"]
    kind = "rc" if windows_rc else "preview"
    match = re.fullmatch(f"v{re.escape(version)}-{kind}" + r"\.([0-9]+)", tag)
    if not match:
        raise ValueError("Expected a preview tag for this version")
    commit = os.environ["GITHUB_SHA"]
    if windows_rc:
        commit = subprocess.check_output(["git", "rev-parse", "--verify", f"refs/tags/{tag}^{{commit}}"], text=True).strip()
        subprocess.run(["git", "merge-base", "--is-ancestor", commit, "HEAD"], check=True)

    def assets():
        draft = get(path)
        if not (draft["draft"] and draft["prerelease"] and draft["tag_name"] == tag
                and draft["target_commitish"] == commit):
            raise ValueError("Expected the same unpublished preview draft")
        return {a["name"]: a.get("digest") for a in draft["assets"]}

    if assets() and windows_rc:
        raise ValueError("A new test certificate requires an empty draft")
    with tempfile.TemporaryDirectory() as tmp:
        folder = Path(tmp)
        prefix = f"WS-Nexus-{version}-"
        if windows_rc:
            package = folder / (prefix + "Windows-x64.zip")
            fetch("WINDOWS", folder / "artifact.zip", package, commit)
            output = folder / "assets"
            subprocess.run([sys.executable, "scripts/windows-preview.py", package, output, "--rc", match[1]], check=True)
            files = sorted(output.iterdir())
        else:
            files = [Path("docs/guide") / (prefix + "Guide.pdf")]
            for target, suffix in [("WINDOWS", "Windows-x64.zip"), ("ARM64", "macOS-arm64.dmg"), ("INTEL", "macOS-x64.dmg")]:
                package = folder / (prefix + suffix)
                fetch(target, folder / "artifact.zip", package)
                files.append(package)
            sums = folder / "SHA256.txt"
            sums.write_text("".join(f"{digest(f)}  {f.name}\n" for f in files))
            files.append(sums)
        expected = {f.name: "sha256:" + digest(f) for f in files}
        for file in files:
            current = assets()
            if file.name in current:
                if current[file.name] != expected[file.name]:
                    raise ValueError("A different attachment already exists")
                continue
            subprocess.run(["gh", "release", "upload", tag, str(file), "-R", REPO], check=True)
        if assets() != expected:
            raise ValueError("Unexpected draft contents")
        if windows_rc and os.environ.get("GITHUB_OUTPUT"):
            name = next(f.name for f in files if f.suffix == ".zip")
            asset = next(a for a in get(path)["assets"] if a["name"] == name)
            with open(os.environ["GITHUB_OUTPUT"], "a") as outputs:
                print(f"asset={int(asset['id'])}", file=outputs)
                print(f"sha256={expected[name].removeprefix('sha256:')}", file=outputs)
        print("All draft digests match. No release has been published.")


if __name__ == "__main__":
    main()
