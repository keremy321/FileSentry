#!/bin/sh
# Answers one HTTP request of freshclam with a file from /mirror, also with a part of it. The tests use it as a small
# server for ClamAV signatures, because the real ones allow only few downloads. In the ClamAV image:
#   nc -lk -p 8080 -e /signature-mirror.sh
# If /mirror/<file>.limited exists, the answer is the one of a server that allows no more downloads.
range=""
read -r _ path _
while read -r name value && [ "$name" != "$(printf '\r')" ]; do
  case "$name" in [Rr]ange:) range="${value#bytes=}"; range="${range%%[!0-9-]*}" ;; esac
done
file="/mirror/${path##*/}"
if [ -f "$file.limited" ]; then
  printf 'HTTP/1.1 429 Too Many Requests\r\nRetry-After: 3600\r\nContent-Length: 0\r\nConnection: close\r\n\r\n'
elif [ ! -f "$file" ]; then
  printf 'HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n'
elif [ -n "$range" ]; then
  length=$((${range#*-} - ${range%-*} + 1))
  printf 'HTTP/1.1 206 Partial Content\r\nContent-Range: bytes %s/%s\r\n' "$range" "$(stat -c %s "$file")"
  printf 'Content-Length: %s\r\nConnection: close\r\n\r\n' "$length"
  tail -c "+$((${range%-*} + 1))" "$file" | head -c "$length"
else
  printf 'HTTP/1.1 200 OK\r\nContent-Length: %s\r\nConnection: close\r\n\r\n' "$(stat -c %s "$file")"
  cat "$file"
fi
