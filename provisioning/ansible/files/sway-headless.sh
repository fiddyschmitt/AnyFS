#!/bin/bash
# Written by the AnyFS lab's playbook: a tiling desktop with no screen, to see anyfs's window as a tiling window
# manager shows it. sway on wlroots' headless backend, drawn in software, with one output of the size asked for, and
# XWayland, which anyfs's window draws through (Avalonia on Linux is an X11 program). It runs only when started,
# never at boot, so the end-to-end tests meet the machine as before.
#
# Its seat takes the VM's own mouse and keyboard (libinput, opened directly through libseat's noop backend, which the
# input group allows). Nothing moves them: they are there because without a pointer in sway's seat XWayland gives a
# click to no window. Clicks come from sway itself (seat seat0 cursor), the wheel from xdotool.
#
#   sway-headless.sh start [WIDTHxHEIGHT]   start it for this account (2560x1440 unless told), unless it runs already
#   sway-headless.sh env                    its variables, to eval: XDG_RUNTIME_DIR, WAYLAND_DISPLAY, DISPLAY, SWAYSOCK
#   sway-headless.sh stop                   stop it; the programs on it lose their display
#
# For example:
#   /opt/anyfs/sway-headless.sh start && eval "$(/opt/anyfs/sway-headless.sh env)"
#   swaymsg exec ./anyfs                                 a program on it, with its variables
#   swaymsg -t get_tree                                  its windows: where, how big, tiled or floating
#   swaymsg seat seat0 cursor set 900 700                the pointer to (900, 700)...
#   swaymsg seat seat0 cursor press button1              ...and a click there, then release button1
#   xdotool mousemove 900 700 click 5                    a turn of the wheel, down, there
#   swaymsg -- output HEADLESS-1 mode --custom 2560x480  another size, while it runs (-- or swaymsg takes --custom)
#   grim shot.png                                        a screenshot of the whole output
set -euo pipefail

# its own runtime folder: one under /run/user goes when the account's last session ends, and sway's sockets with it
dir="/tmp/anyfs-sway-$(id -u)"
envfile="$dir/env"

running() {
    [ -s "$envfile" ] || return 1
    # shellcheck disable=SC1090
    (. "$envfile" && swaymsg -t get_version >/dev/null 2>&1)
}

case "${1:-}" in
    start)
        size="${2:-2560x1440}"
        if running; then
            cat "$envfile"
            exit 0
        fi
        rm -rf "$dir"
        mkdir -m 0700 "$dir"
        cat > "$dir/config" <<EOF
output HEADLESS-1 mode --custom $size position 0 0
xwayland force
font pango:DejaVu Sans 10
exec $(readlink -f "$0") record
EOF
        XDG_RUNTIME_DIR="$dir" WLR_BACKENDS=headless,libinput WLR_LIBINPUT_NO_DEVICES=1 LIBSEAT_BACKEND=noop \
            WLR_RENDERER=pixman WLR_HEADLESS_OUTPUTS=1 \
            setsid sway -c "$dir/config" > "$dir/sway.log" 2>&1 < /dev/null &
        for _ in $(seq 1 100); do
            running && break
            sleep 0.1
        done
        if ! running; then
            echo "sway did not start; the end of $dir/sway.log:" >&2
            tail -n 30 "$dir/sway.log" >&2
            exit 1
        fi
        cat "$envfile"
        ;;
    env)
        running || { echo "sway is not running: $0 start" >&2; exit 1; }
        cat "$envfile"
        ;;
    stop)
        if running; then
            (. "$envfile" && swaymsg exit >/dev/null 2>&1) || true
        fi
        for _ in $(seq 1 50); do
            pgrep -u "$(id -u)" -x sway >/dev/null || break
            sleep 0.1
        done
        pkill -u "$(id -u)" -x sway 2>/dev/null || true
        ;;
    record)
        # sway runs this from its config: the variables it gives its own programs, written down for everyone else's
        {
            printf 'export XDG_RUNTIME_DIR=%q\n' "$XDG_RUNTIME_DIR"
            printf 'export WAYLAND_DISPLAY=%q\n' "$WAYLAND_DISPLAY"
            printf 'export DISPLAY=%q\n' "${DISPLAY:-}"
            printf 'export SWAYSOCK=%q\n' "$SWAYSOCK"
        } > "$envfile.tmp"
        mv "$envfile.tmp" "$envfile"
        ;;
    *)
        echo "usage: $0 start [WIDTHxHEIGHT] | env | stop" >&2
        exit 2
        ;;
esac
