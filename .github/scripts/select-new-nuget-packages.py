"""Select NuGet packages whose exact versions are still unpublished."""

from pathlib import Path
from shutil import copy2
from urllib.error import HTTPError
from urllib.parse import quote
from urllib.request import Request, urlopen
from xml.etree import ElementTree
from zipfile import ZipFile
import sys


def is_published(package):
    with ZipFile(package) as archive:
        manifest, = (name for name in archive.namelist() if name.endswith(".nuspec"))
        metadata = ElementTree.fromstring(archive.read(manifest)).find("{*}metadata")
        package_id = quote(metadata.findtext("{*}id").lower(), safe="")
        version = metadata.findtext("{*}version").lower().split("+", 1)[0]
        version = quote(version, safe="")

    url = f"https://api.nuget.org/v3-flatcontainer/{package_id}/{version}/{package_id}.{version}.nupkg"
    try:
        with urlopen(Request(url, method="HEAD"), timeout=30):
            return True
    except HTTPError as error:
        if error.code != 404:
            raise
        return False


def select_packages(source, destination):
    packages = sorted(source.glob("*.nupkg"))
    if not packages:
        raise SystemExit(f"No NuGet packages found in {source}.")

    destination.mkdir(exist_ok=True)
    for package in packages:
        if is_published(package):
            print(f"Already on NuGet.org: {package.name}")
            continue

        copy2(package, destination)
        symbols = package.with_suffix(".snupkg")
        if symbols.is_file():
            copy2(symbols, destination)
        print(f"Ready to publish: {package.name}")


if __name__ == "__main__":
    source, destination = map(Path, sys.argv[1:])
    select_packages(source, destination)
