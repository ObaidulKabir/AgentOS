#!/usr/bin/env bash
# Installs a pinned gVisor release as Docker's "runsc" runtime, on a CI machine only.
set -euo pipefail
url=https://github.com/gvisor/gvisor/releases/download/release-20261228.0/gvisor-x86_64.tar.zstd
sha256=aa9c5deff6f0c112ebccf9342ecf595a875e4a94fc576ae723cdec42a627834d
work=$(mktemp -d)
curl -fsSL --retry 3 -o "$work/gvisor.tar.zstd" "$url"
echo "$sha256  $work/gvisor.tar.zstd" | sha256sum --check
sudo tar --zstd -xf "$work/gvisor.tar.zstd" -C /usr/local/bin
rm -r "$work"
sudo /usr/local/bin/runsc install
sudo systemctl restart docker
docker info --format '{{range $name, $runtime := .Runtimes}}{{$name}} {{end}}'
