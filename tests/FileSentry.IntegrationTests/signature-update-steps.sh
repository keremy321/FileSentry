#!/bin/sh
# Runs the start and the update of deploy/docker-compose.low-resource.yml again and again with a real ClamAV, and
# disturbs another step each time. After every time there must be one complete set, and the next start must work.
# SignatureUpdateTests runs this in a container of the ClamAV image, with small sets of signatures:
#   /sets/old          before the update
#   /sets/new          what the update downloads: daily with the other file extension, and bytecode in addition
#   /sets/broken       a download that ClamAV cannot load
#   /sets/interrupted  "old" with "new" next to it, after a stop while the new files were put in place
#   /sets/malware      a file that ClamAV must find with every set
#
# Usage: signature-update-steps.sh <old, broken, or interrupted> <power-loss or error> <script>
#   broken      like "old", but the update downloads the broken set. The old files must stay as they are.
#   power-loss  kills all processes before the step. Everything that was not flushed to the disk is then empty.
#   error       the step does nothing and fails, like with a full disk.
set -eu
first="$1" disturbance="$2" script="$3"
signatures=/var/lib/clamav
download=/sets/new allowed=/sets/new
if [ "$first" = broken ]; then first=old download=/sets/broken allowed=/sets/old; fi
export disturbance download

fail() {
  echo "FAILED after a disturbance at step $step, '$(cat /run/disturbed)': $1"
  ls -lR "$signatures"
  cat /run/log
  exit 1
}

# Each of these commands is one step: all that change files or start something, and others whose result matters.
mkdir /steps
cat > /steps/step << 'STEP'
#!/bin/sh
name="${0##*/}"
PATH="${PATH#/steps:}"
if [ "$name" = sleep ]; then # no step, only shorter than in reality
  if [ "$1" != 86400 ]; then set -- 0.1; fi
  exec sleep "$@"
fi
number=$(($(cat /run/step) + 1))
echo "$number" > /run/step
if [ "$number" = "$(cat /run/disturbed-step)" ]; then
  echo "$name $*" > /run/disturbed
  if [ "$disturbance" = error ]; then exit 1; fi
  pkill -9 -s "$(cat /run/session)"
fi
case "$name" in
  clamd) exec clamd "$@" ;;
  freshclam)
    for argument in "$@"; do case "$argument" in --datadir=*) next="${argument#*=}" ;; esac; done
    if [ -e /run/download ]; then
      rm "$next/daily.cvd"
      cp "$download"/* "$next/"
    fi
    echo 'main.cvd database is up-to-date (version: 1)'
    echo 'daily.cld updated (version: 1)'
    ;;
  sync)
    sync "$@" || exit
    if [ "$1" = -f ]; then shift; fi
    find "$1" -type f -exec stat -c %i {} + >> /run/flushed
    ;;
  *) "$name" "$@" ;;
esac
STEP
chmod 755 /steps/step
for command in install cp ln mv rm sync clamd freshclam sleep sha256sum flock find od readlink sed; do ln -s step "/steps/$command"; done

# Starts the script, and waits until it waits for the next update or ends.
start() {
  echo 0 > /run/step
  : > /run/disturbed
  # shellcheck disable=SC2016
  PATH="/steps:$PATH" setsid sh -c 'echo $$ > /run/session; exec sh -euc "$1" clamav' sh "$script" > /run/log 2>&1 &
  session=$!
  while is_running && ! pgrep -xf 'sleep 86400' > /dev/null; do sleep 0.1; done
}

is_running() { kill -0 "$session" 2> /dev/null; }

stop() {
  pkill -9 -s "$(cat /run/session)" || true
  wait "$session" 2> /dev/null || true
}

# "\104" is the size of the file, 68 bytes.
finds_malware() {
  { printf 'zINSTREAM\0\0\0\0\104'; cat /sets/malware; printf '\0\0\0\0'; } | nc -w 5 127.0.0.1 3310 | grep -q FOUND
}

# Also what the default deployment would find. Every file is exactly the old or the new one.
check_set() {
  [ -e "$signatures/main.cvd" ] || fail 'main is missing.'
  [ -e "$signatures/daily.cvd" ] || [ -e "$signatures/daily.cld" ] || fail 'daily is missing.'
  for file in /sets/old/filesentry.*; do
    cmp -s "$file" "$signatures/${file##*/}" || fail "${file##*/} is missing or damaged."
  done
  for file in "$signatures"/*.c[vl]d; do
    cmp -s "$file" "/sets/old/${file##*/}" || cmp -s "$file" "$allowed/${file##*/}" || fail "${file##*/} is damaged."
  done
}

# The start script of the default deployment has written our own rules directly before.
cp "$signatures"/filesentry.* /sets/old/
cp "$signatures"/filesentry.* /sets/interrupted/

step=0 updated=0
while true; do
  step=$((step + 1))
  find "$signatures" -mindepth 1 -delete
  cp -a "/sets/$first/." "$signatures/"
  find "$signatures" -type f -exec stat -c %i {} + > /run/flushed

  echo "$step" > /run/disturbed-step
  touch /run/download
  start
  if [ ! -s /run/disturbed ]; then break; fi # there are no more steps
  if is_running; then
    [ "$disturbance" = error ] || fail 'the script was not killed.'
    finds_malware || fail 'ClamAV does not scan.'
  elif [ "$disturbance" = power-loss ]; then
    find "$signatures" -type f | while read -r file; do
      grep -qx "$(stat -c %i "$file")" /run/flushed || : > "$file"
    done
  fi
  stop
  check_set

  disturbed="$(cat /run/disturbed)"
  echo 0 > /run/disturbed-step
  rm /run/download
  start
  echo "$disturbed" > /run/disturbed
  is_running || fail 'the next start did not work.'
  finds_malware || fail 'ClamAV does not scan after the next start.'
  stop
  check_set
  [ ! -e "$signatures/daily.cvd" ] || [ ! -e "$signatures/daily.cld" ] || fail 'there are two daily files.'
  [ -z "$(find "$signatures" -mindepth 1 '(' -type d -o -name update.tmp ')')" ] || fail 'temporary files are left.'
  if [ -e "$signatures/daily.cld" ]; then updated=$((updated + 1)); fi
done
finds_malware || fail 'ClamAV does not scan.'
stop
check_set
if [ "$download" = /sets/broken ]; then
  grep -q 'did not pass their test' /run/log || fail 'the broken signatures were not tested.'
else
  [ -e "$signatures/daily.cld" ] || fail 'the update without a disturbance did not work.'
fi
echo "PASSED: $((step - 1)) steps. After $updated of them ClamAV had the new signatures."
