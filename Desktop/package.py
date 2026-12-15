"""Publish self-contained x64 builds, including dependencies and license notices."""
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import tarfile
import tempfile
import zipfile

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / "dist"
PROJECT = ROOT / "Desktop" / "Prism"
OUT.mkdir(exist_ok=True)


def publish(rid, destination):
    subprocess.run(["dotnet", "publish", str(PROJECT / "Prism.csproj"), "-c", "Release",
                    "-r", rid, "--self-contained", "true", "-p:DebugType=None", "-o", str(destination)],
                   check=True)
    metadata = json.loads((PROJECT / "obj" / "project.assets.json").read_text())
    packages = Path(next(iter(metadata["packageFolders"])))
    notices = destination / "Licenses"
    for package in metadata["libraries"].values():
        if package["type"] != "package":
            continue
        for file in (packages / package["path"]).iterdir():
            if file.name.lower() in ("license", "license.txt", "third-party-notices.txt"):
                name = package["path"].replace("/", "-") + "-" + file.name
                shutil.copyfile(file, notices / name)
    runtime = json.loads((destination / "Prism.runtimeconfig.json").read_text())
    version = runtime["runtimeOptions"]["includedFrameworks"][0]["version"]
    for file in ("LICENSE.TXT", "THIRD-PARTY-NOTICES.TXT"):
        shutil.copyfile(packages / f"microsoft.netcore.app.runtime.{rid}" / version / file,
                        notices / ("dotnet-" + file))
    executable = destination / ("Prism.exe" if rid == "win-x64" else "Prism")
    if not executable.exists():
        raise FileNotFoundError(executable)
    executable.chmod(0o755)


def package(rid):
    with tempfile.TemporaryDirectory() as temp:
        path = Path(temp) / ("Prism-" + rid)
        publish(rid, path)
        if rid == "win-x64":
            archive = OUT / (path.name + ".zip")
            with zipfile.ZipFile(archive, "w", zipfile.ZIP_DEFLATED) as bundle:
                for file in sorted(path.rglob("*")):
                    if file.is_file():
                        bundle.write(file, file.relative_to(path.parent))
        else:
            archive = OUT / (path.name + ".tar.gz")
            with tarfile.open(archive, "w:gz", compresslevel=6) as bundle:
                bundle.add(path, arcname=path.name)
        print(hashlib.sha256(archive.read_bytes()).hexdigest(), archive.name)


if __name__ == "__main__":
    for target in ("win-x64", "linux-x64"):
        package(target)
