#!/usr/bin/env bash
# Start GameHelper2 only after Path of Exile 2 was started manually through Steam.

set -euo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
GH2_PROC_ROOT="${GH2_PROC_ROOT:-/proc}"
GH2_HELPER_PROC_ROOT="${GH2_HELPER_PROC_ROOT:-/proc}"
GH2_HEARTBEAT_DIR="${GH2_HEARTBEAT_DIR:-/tmp}"
POE2_APP_ID="${POE2_APP_ID:-2694490}"
GH2_LOCK_FILE="${GH2_LOCK_FILE:-${XDG_RUNTIME_DIR:-/tmp}/gamehelper2-poe2-${UID}.lock}"

exec 9>"$GH2_LOCK_FILE"
if ! flock -n 9; then
  echo "GameHelper2 is already running for this desktop session." >&2
  exit 9
fi

normalize_process_name() {
  local value="$1"
  value="${value##*\\}"
  value="${value##*/}"
  printf '%s\n' "${value,,}"
}

process_name_matches_poe() {
  local pid_dir="$1" value="" name
  if [[ -r "$pid_dir/cmdline" ]]; then
    IFS= read -r -d '' value < "$pid_dir/cmdline" || true
    name="$(normalize_process_name "$value")"
    [[ "$name" == pathofexile* ]] && return 0
  fi
  if [[ -r "$pid_dir/comm" ]]; then
    IFS= read -r value < "$pid_dir/comm" || true
    name="$(normalize_process_name "$value")"
    [[ "$name" == pathofexile* ]] && return 0
  fi
  return 1
}

process_has_poe2_identity() {
  local pid_dir="$1" entry
  [[ -r "$pid_dir/environ" ]] || return 1
  while IFS= read -r -d '' entry; do
    case "$entry" in
      "SteamAppId=$POE2_APP_ID"|"SteamGameId=$POE2_APP_ID"|"STEAM_COMPAT_APP_ID=$POE2_APP_ID")
        return 0
        ;;
      STEAM_COMPAT_DATA_PATH=*/compatdata/"$POE2_APP_ID"|STEAM_COMPAT_DATA_PATH=*/compatdata/"$POE2_APP_ID"/*)
        return 0
        ;;
    esac
  done < "$pid_dir/environ"
  return 1
}

process_has_poe2_install_path() {
  local pid_dir="$1" cmdline=""
  [[ -r "$pid_dir/cmdline" ]] || return 1
  cmdline="$(tr '\0' '\n' < "$pid_dir/cmdline" 2>/dev/null || true)"
  cmdline="${cmdline//\\//}"
  cmdline="${cmdline,,}"
  [[ "$cmdline" == *"/path of exile 2/"*"pathofexile"*".exe"* ]]
}

is_poe2_process() {
  local pid_dir="$1"
  process_name_matches_poe "$pid_dir" &&
    { process_has_poe2_identity "$pid_dir" || process_has_poe2_install_path "$pid_dir"; }
}

find_poe2_process() {
  local pid_dir
  for pid_dir in "$GH2_PROC_ROOT"/[0-9]*; do
    [[ -d "$pid_dir" ]] || continue
    if is_poe2_process "$pid_dir"; then
      poe2_process="$pid_dir"
      return 0
    fi
  done
  return 1
}

if ! find_poe2_process; then
  echo "Path of Exile 2 is not running. Start it through Steam first, then run this script." >&2
  exit 3
fi

if [[ -z "${GAMEHELPER2_EXE:-}" ]]; then
  for gh2_exe_candidate in \
    "$SCRIPT_DIR/GameHelper.exe" \
    "$SCRIPT_DIR/GameHelper/bin/Release/net10.0-windows/win-x64/GameHelper.exe"; do
    if [[ -f "$gh2_exe_candidate" ]]; then
      GAMEHELPER2_EXE="$gh2_exe_candidate"
      break
    fi
  done
  GAMEHELPER2_EXE="${GAMEHELPER2_EXE:-$SCRIPT_DIR/GameHelper.exe}"
fi
GH2_POLL_INTERVAL="${GH2_POLL_INTERVAL:-1}"
GH2_GAME_MISS_LIMIT="${GH2_GAME_MISS_LIMIT:-10}"
GH2_HELPER_START_LIMIT="${GH2_HELPER_START_LIMIT:-10}"
# This limits only GameHelper2's native overlay/data loop; it never changes PoE2's frame rate.
GAMEHELPER2_NATIVE_FPS_LIMIT="${GAMEHELPER2_NATIVE_FPS_LIMIT:-20}"
[[ "$GH2_GAME_MISS_LIMIT" =~ ^[1-9][0-9]*$ ]] || {
  echo "GH2_GAME_MISS_LIMIT must be a positive integer." >&2
  exit 2
}
[[ "$GH2_HELPER_START_LIMIT" =~ ^[1-9][0-9]*$ ]] || {
  echo "GH2_HELPER_START_LIMIT must be a positive integer." >&2
  exit 2
}
if [[ ! "$GAMEHELPER2_NATIVE_FPS_LIMIT" =~ ^(0|[1-9][0-9]{0,2})$ ]] ||
   (( 10#$GAMEHELPER2_NATIVE_FPS_LIMIT > 240 )); then
  echo "GAMEHELPER2_NATIVE_FPS_LIMIT must be an integer from 0 to 240." >&2
  exit 2
fi

# shellcheck source=scripts/steam-proton-env.sh
source "$SCRIPT_DIR/scripts/steam-proton-env.sh"

[[ -f "$GAMEHELPER2_EXE" ]] || {
  echo "GameHelper2 executable not found: $GAMEHELPER2_EXE" >&2
  exit 4
}
[[ -n "${STEAM_ROOT:-}" && -d "$STEAM_ROOT/steamapps" ]] || {
  echo "Steam root is unavailable. Set STEAM_ROOT to the directory containing steamapps/." >&2
  exit 5
}
[[ -n "${POE2_LIBRARY:-}" && -d "$POE2_LIBRARY/steamapps" ]] || {
  echo "PoE2 Steam library is unavailable. Set POE2_LIBRARY to the library directory." >&2
  exit 6
}
[[ -n "${PROTON:-}" && -x "$PROTON" ]] || {
  echo "Proton runner is unavailable. Set PROTON to its executable." >&2
  exit 7
}

compat_data="$POE2_LIBRARY/steamapps/compatdata/$POE2_APP_ID"
[[ -d "$compat_data/pfx" ]] || {
  echo "PoE2 Proton prefix not found: $compat_data/pfx" >&2
  exit 8
}

git_worker_pid=""
helper_pid=""
helper_pgid=""
helper_heartbeat=""
helper_managed_pid=""

is_own_helper_process() {
  local pid="$1" entry="" executable="" owner_seen=0 heartbeat_seen=0
  local pid_dir="$GH2_HELPER_PROC_ROOT/$pid"
  [[ "$pid" =~ ^[1-9][0-9]*$ && -r "$pid_dir/cmdline" && -r "$pid_dir/environ" ]] || return 1
  # Wine's Windows PID is not a Linux PID. Ownership is inherited from this
  # launcher, and an exact executable argument excludes Proton/shell wrappers.
  {
    IFS= read -r -d '' entry || true
    executable="$(normalize_process_name "$entry")"
    case "$executable" in
      gamehelper.exe) ;;
      wine|wine64|wine-preloader|wine64-preloader)
        executable=""
        while IFS= read -r -d '' entry; do
          if [[ "$(normalize_process_name "$entry")" == gamehelper.exe ]]; then
            executable=gamehelper.exe
            break
          fi
        done
        [[ "$executable" == gamehelper.exe ]] || return 1
        ;;
      *) return 1 ;;
    esac
  } < "$pid_dir/cmdline"
  while IFS= read -r -d '' entry; do
    [[ "$entry" == "GAMEHELPER2_OVERLAY_OWNER_PID=$$" ]] && owner_seen=1
    [[ "$entry" == "GAMEHELPER2_OVERLAY_HEARTBEAT=$helper_heartbeat" ]] && heartbeat_seen=1
  done < "$pid_dir/environ"
  (( owner_seen && heartbeat_seen ))
}

find_own_helper_process() {
  local pid_dir pid
  for pid_dir in "$GH2_HELPER_PROC_ROOT"/[0-9]*; do
    [[ -d "$pid_dir" ]] || continue
    pid="${pid_dir##*/}"
    if is_own_helper_process "$pid" && kill -0 "$pid" 2>/dev/null; then
      helper_managed_pid="$pid"
      return 0
    fi
  done
  return 1
}

stop_helper() {
  # The existing negative timestamp is an explicit native shutdown, not a
  # heartbeat expiry; it bypasses authenticated reconnection grace.
  if [[ -n "$helper_heartbeat" ]]; then
    printf '%s\n' '-1 0 0 0 0 0' > "$helper_heartbeat" 2>/dev/null || true
    [[ -n "$helper_managed_pid" ]] || find_own_helper_process || true
  fi
  if [[ -n "$git_worker_pid" ]]; then
    kill -TERM "$git_worker_pid" 2>/dev/null || true
    wait "$git_worker_pid" 2>/dev/null || true
    git_worker_pid=""
  fi
  if [[ -n "$helper_managed_pid" ]] && is_own_helper_process "$helper_managed_pid"; then
    kill -TERM "$helper_managed_pid" 2>/dev/null || true
    for _ in {1..10}; do
      ! is_own_helper_process "$helper_managed_pid" && break
      ! kill -0 "$helper_managed_pid" 2>/dev/null && break
      sleep 0.1
    done
    if is_own_helper_process "$helper_managed_pid"; then
      kill -KILL "$helper_managed_pid" 2>/dev/null || true
    fi
  fi
  if [[ -n "$helper_pgid" ]] && kill -0 -- "-$helper_pgid" 2>/dev/null; then
    kill -TERM -- "-$helper_pgid" 2>/dev/null || true
    for _ in {1..10}; do
      ! kill -0 -- "-$helper_pgid" 2>/dev/null && break
      sleep 0.1
    done
    if kill -0 -- "-$helper_pgid" 2>/dev/null; then
      kill -KILL -- "-$helper_pgid" 2>/dev/null || true
    fi
  fi
  [[ -n "$helper_pid" ]] && wait "$helper_pid" 2>/dev/null || true
  [[ -n "$helper_heartbeat" ]] && rm -f -- "$helper_heartbeat"
  helper_pid=""
  helper_pgid=""
  helper_heartbeat=""
  helper_managed_pid=""
}
trap 'stop_helper' EXIT
trap 'exit 130' INT TERM

# Never adopt an inherited or PID-suffixed heartbeat. This launcher owns one
# private Unix file, also passed unchanged through Proton to the managed host.
heartbeat_dir="$(cd -- "$GH2_HEARTBEAT_DIR" && pwd -P)"
helper_heartbeat="$(mktemp -- "$heartbeat_dir/gamehelper2-gpu-overlay-$$-XXXXXXXX.alive")"
export GAMEHELPER2_OVERLAY_OWNER_PID="$$"
export GAMEHELPER2_OVERLAY_HEARTBEAT="$helper_heartbeat"

GAMEHELPER2_OVERLAY_BACKEND="${GAMEHELPER2_OVERLAY_BACKEND:-native-gpu}"
PROTON_USE_WINED3D="${PROTON_USE_WINED3D:-1}"

# Activation is local and precedes assembly discovery. Network/build work runs separately.
if command -v python3 >/dev/null && [[ -f "$SCRIPT_DIR/scripts/git-plugin-worker.py" ]]; then
  timeout 120s python3 "$SCRIPT_DIR/scripts/git-plugin-worker.py" activate "$(dirname -- "$GAMEHELPER2_EXE")" || {
    echo "Plugin activation failed; refusing launch until installation recovery completes." >&2
    exit 10
  }
  python3 "$SCRIPT_DIR/scripts/git-plugin-worker.py" serve "$(dirname -- "$GAMEHELPER2_EXE")" &
  git_worker_pid=$!
  export GAMEHELPER2_GIT_WORKER=1
fi

echo "Path of Exile 2 detected; starting GameHelper2 only."
(
  cd -- "$(dirname -- "$GAMEHELPER2_EXE")"
  exec setsid env \
    STEAM_COMPAT_DATA_PATH="$compat_data" \
    STEAM_COMPAT_CLIENT_INSTALL_PATH="$STEAM_ROOT" \
    STEAM_COMPAT_APP_ID="$POE2_APP_ID" \
    GAMEHELPER2_OVERLAY_BACKEND="$GAMEHELPER2_OVERLAY_BACKEND" \
    GAMEHELPER2_NATIVE_FPS_LIMIT="$GAMEHELPER2_NATIVE_FPS_LIMIT" \
    PROTON_USE_WINED3D="$PROTON_USE_WINED3D" \
    "$PROTON" runinprefix "$GAMEHELPER2_EXE" 9>&-
) &
helper_pid=$!
helper_pgid="$helper_pid"

echo "GameHelper2 started. It will stop automatically when Path of Exile 2 exits."
game_misses=0
helper_start_checks=0
helper_wrapper_status=""
helper_published=0
while true; do
  if [[ -n "$helper_managed_pid" ]] &&
     { ! is_own_helper_process "$helper_managed_pid" || ! kill -0 "$helper_managed_pid" 2>/dev/null; }; then
    # A crashed host may leave its last heartbeat on disk. Its Linux process,
    # not file existence or the Windows PID in a filename, owns this lifetime.
    echo "GameHelper2 exited."
    break
  fi
  [[ -n "$helper_managed_pid" ]] || find_own_helper_process || true
  if [[ -n "$helper_managed_pid" && -s "$helper_heartbeat" ]]; then
    helper_published=1
  fi
  if ! kill -0 "$helper_pid" 2>/dev/null; then
    if [[ -z "$helper_wrapper_status" ]]; then
      set +e
      wait "$helper_pid" 2>/dev/null
      helper_wrapper_status=$?
      set -e
    fi
    if (( ! helper_published )); then
      (( helper_start_checks += 1 ))
      if (( helper_start_checks >= GH2_HELPER_START_LIMIT )); then
        echo "GameHelper2 exited before publishing its heartbeat."
        stop_helper
        exit "$helper_wrapper_status"
      fi
    fi
  fi

  # A quickly restarted game must not keep the previous helper alive.
  if is_poe2_process "$poe2_process"; then
    game_misses=0
  else
    (( game_misses += 1 ))
    if (( game_misses >= GH2_GAME_MISS_LIMIT )); then
      echo "Path of Exile 2 remained absent for $game_misses checks; stopping GameHelper2."
      stop_helper
      exit 0
    fi
  fi
  sleep "$GH2_POLL_INTERVAL"
done

# A wrapper that outlives a crashed managed host must not hold the lock while
# waiting indefinitely. Cleanup terminates only our dedicated helper group.
if [[ -z "$helper_wrapper_status" ]] && ! kill -0 "$helper_pid" 2>/dev/null; then
  set +e
  wait "$helper_pid" 2>/dev/null
  helper_wrapper_status=$?
  set -e
fi
status="${helper_wrapper_status:-0}"
stop_helper
exit "$status"
