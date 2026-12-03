#!/bin/sh
set -eu

output=${1:?Pass the directory for libintersim_vad.so}
mkdir -p "$output"
output=$(cd "$output" && pwd)
source_dir=$(mktemp -d)
trap 'rm -rf "$source_dir"' EXIT

url=https://files.pythonhosted.org/packages/5a/8d/0597fa376df2f11dbd28fd4dca333d063d6f8fd993eb32563b80d09c6fc6/webrtcvad_wheels-2.0.14.post1.tar.gz
if [ "$#" -ge 2 ]; then
    cp "$2" "$source_dir/source.tar.gz"
else
    curl --fail --location --silent --show-error --retry 3 "$url" -o "$source_dir/source.tar.gz"
fi
cd "$source_dir"
echo 'c740e93d24b5d0d7ecdd5548c43e37e2c88564826e869c861d5e3fa7f1cee7ff  source.tar.gz' | sha256sum -c -
tar -xzf source.tar.gz --strip-components=1
cc -DWEBRTC_POSIX -O2 -fPIC -shared -pthread -Icbits \
    cbits/webrtc/common_audio/signal_processing/*.c cbits/webrtc/common_audio/vad/*.c \
    -o "$output/libintersim_vad.so"
cp LICENSE "$output/WEBRTC-VAD-LICENSE"
