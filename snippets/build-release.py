import hashlib
import json
import os
import re
from pathlib import Path
from zipfile import ZIP_DEFLATED, ZipFile

name = os.environ["PACKAGE_NAME"]
package = Path("Packages") / name
manifest = json.loads((package / "package.json").read_text(encoding="utf-8"))
if manifest["name"] != name:
    raise SystemExit("Unexpected package name")
version = manifest["version"]
if not re.fullmatch(r"(?:0|[1-9][0-9]*)(?:\.(?:0|[1-9][0-9]*)){2}", version):
    raise SystemExit("Expected a stable MAJOR.MINOR.PATCH package version")
tag = f"v{version}"
output = Path(os.environ["RUNNER_TEMP"]) / "vpm-release"
output.mkdir()
archive = output / f"{name}-{version}.zip"
repo = os.environ["GITHUB_REPOSITORY"]
manifest["url"] = f"{os.environ['GITHUB_SERVER_URL']}/{repo}/releases/download/{tag}/{archive.name}"

with ZipFile(archive, "w", ZIP_DEFLATED) as bundle:
    for entry in sorted(package.rglob("*")):
        if entry.is_file() and entry != package / "package.json":
            bundle.write(entry, entry.relative_to(package).as_posix())
    bundle.writestr("package.json", json.dumps(manifest, indent=2) + "\n")

manifest["zipSHA256"] = hashlib.sha256(archive.read_bytes()).hexdigest()
(output / "package.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as github_output:
    github_output.write(f"tag={tag}\narchive={archive}\nmanifest={output / 'package.json'}\n")
