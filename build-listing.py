import json
import os
import re
import shutil
import subprocess
import sys
from pathlib import Path


def build_listing(releases, package_name, repo, pages_url):
    versions = {}
    for release in releases:
        if release["draft"] or release["prerelease"]:
            continue
        tag = release["tag_name"]
        if not re.fullmatch(r"v[0-9]+\.[0-9]+\.[0-9]+", tag):
            continue
        version = tag[1:]
        assets = {asset["name"]: asset for asset in release["assets"] if asset["state"] == "uploaded"}
        archive = assets.get(f"{package_name}-{version}.zip")
        if archive is None:
            continue

        manifest_asset_id = assets["package.json"]["id"]
        contents = subprocess.check_output([
            "gh", "api", "-H", "Accept: application/octet-stream",
            f"repos/{repo}/releases/assets/{manifest_asset_id}",
        ])
        manifest = json.loads(contents)
        if manifest["name"] != package_name or manifest["version"] != version:
            raise ValueError(f"Package name or version does not match release {tag}")
        checksum = manifest.get("zipSHA256", "")
        if not re.fullmatch(r"[0-9a-f]{64}", checksum):
            raise ValueError(f"Missing or invalid ZIP checksum in release {tag}")
        if archive.get("digest") and archive["digest"] != "sha256:" + checksum:
            raise ValueError(f"ZIP checksum does not match release {tag}")

        manifest["url"] = archive["browser_download_url"]
        manifest["changelogUrl"] = release["html_url"]
        versions[version] = manifest

    return {
        "name": "Ranhai's NDMF Extensions",
        "id": f"{package_name}.listing",
        "url": pages_url.rstrip("/") + "/index.json",
        "author": "ranhai613",
        "packages": {package_name: {"versions": versions}},
    }


if __name__ == "__main__":
    releases_file, pages_url, output_directory = sys.argv[1:]
    pages = json.loads(Path(releases_file).read_text(encoding="utf-8"))
    releases = (release for page in pages for release in page)
    listing = build_listing(releases, os.environ["PACKAGE_NAME"], os.environ["GITHUB_REPOSITORY"], pages_url)
    output = Path(output_directory)
    output.mkdir(parents=True, exist_ok=True)
    for asset in ("index.html", "site.css"):
        shutil.copyfile(Path(__file__).with_name(asset), output / asset)
    (output / "index.json").write_text(json.dumps(listing, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
