#!/bin/bash
# Run inside a clean Linux container with release files at /release and test output at /results.
set -euo pipefail

family=${1:?package manager family required}
kind=${2:?package kind required}
version=${3:?release version required}
arch=${4:?release architecture required}
results=/results
asset=/release
desktop_user=custos-smoke

stage() {
  printf 'desktop: %s\n' "$1" | tee "$results/stage"
}

fail() {
  printf '%s\n' "$1" >&2
  exit 1
}

stage prepare
[[ $version =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || fail "Invalid release version $version."
case "$arch" in
  x64) deb_arch=amd64; rpm_arch=x86_64 ;;
  arm64) deb_arch=arm64; rpm_arch=aarch64 ;;
  *) fail "Unknown release architecture $arch." ;;
esac
test "$(uname -m)" = "$rpm_arch" || fail "The container architecture does not match $arch."

work=$(mktemp -d)
chmod 755 "$work"
xvfb_pid=
gui_pid=
agent_pid=
stop_process() {
  if [ -n "$1" ]; then
    kill "$1" 2>/dev/null || true
    wait "$1" 2>/dev/null || true
  fi
}
cleanup() {
  stop_process "$gui_pid"
  stop_process "$agent_pid"
  stop_process "$xvfb_pid"
  rm -rf -- "$work"
}
trap cleanup EXIT

apt_install() {
  DEBIAN_FRONTEND=noninteractive apt-get install -y "$@"
}

stage install
case "$family" in
  zypper) zypper --non-interactive --gpg-auto-import-keys refresh ;;
  apt|dnf|pacman) ;;
  *) fail "Unknown package manager family $family." ;;
esac

gui=/usr/bin/custos-gui
agent=/usr/bin/custos
case "$kind:$family" in
  deb:apt)
    deb="$asset/custos-desktop_${version}_$deb_arch.deb"
    dpkg-deb --field "$deb" Depends
    apt-get update -qq
    apt_install "$deb"
    test "$(dpkg-query -W -f='${db:Status-Status} ${Version} ${Architecture}' custos-desktop)" = "installed $version $deb_arch"
    ;;
  rpm:dnf|rpm:zypper)
    rpm="$asset/custos-desktop-$version-1.$rpm_arch.rpm"
    if [ "$family" = dnf ]; then
      dnf -y install "$rpm"
    else
      zypper --non-interactive install "$rpm"
    fi
    test "$(rpm -q --qf '%{VERSION}-%{RELEASE} %{ARCH}' custos-desktop)" = "$version-1 $rpm_arch"
    ;;
  archive:*)
    # The standalone archive has no system package metadata. Install its native runtime dependencies.
    case "$family" in
      apt)
        apt-get update -qq
        icu=$(apt-cache pkgnames libicu | awk '/^libicu[0-9]+$/' | sort -V | tail -1)
        ssl=$(apt-cache pkgnames libssl | awk '/^libssl(1\.1|3|3t64)$/' | sort -V | tail -1)
        test -n "$icu" && test -n "$ssl" || fail "No ICU or OpenSSL package is available."
        apt_install --no-install-recommends tar gzip "$icu" "$ssl" libstdc++6 libgssapi-krb5-2 zlib1g \
          libx11-6 libx11-xcb1 libice6 libsm6 libfontconfig1 libxext6 libxrandr2 libxi6 libxkbcommon0
        ;;
      dnf)
        dnf -y install tar gzip libicu openssl-libs libstdc++ krb5-libs zlib libX11 libX11-xcb libICE libSM \
          fontconfig libXext libXrandr libXi libxkbcommon
        ;;
      zypper)
        icu=$(zypper --non-interactive -q search -t package libicu | awk -F'|' '{gsub(/ /, "", $2); print $2}' \
          | awk '/^libicu[0-9_]+$/' | sort -V | tail -1)
        test -n "$icu" || fail "No ICU package is available."
        zypper --non-interactive install --no-recommends tar gzip "$icu" libopenssl3 libstdc++6 \
          'libgssapi_krb5.so.2()(64bit)' libz1 libX11-6 libX11-xcb1 libICE6 libSM6 fontconfig libXext6 libXrandr2 libXi6 libxkbcommon0
        ;;
      pacman)
        pacman -Syu --noconfirm --needed tar gzip icu openssl gcc-libs krb5 zlib libx11 libice libsm fontconfig \
          libxext libxrandr libxi libxkbcommon
        ;;
    esac
    bundle="custos-linux-desktop-$version-$arch"
    tar -xzf "$asset/$bundle.tar.gz" -C "$work"
    gui="$work/$bundle/custos-gui"
    if [ "${CUSTOS_COMPAT_GUI_AGENT:-0}" = 1 ]; then
      mkdir "$work/agent"
      tar -xzf "$asset/custos-linux-$arch.tar.gz" -C "$work/agent"
      agent="$work/agent/custos"
    fi
    ;;
  *) fail "Package kind $kind is incompatible with package manager $family." ;;
esac

stage binaries
test -x "$gui"
gui_version=$("$gui" --version)
printf 'Desktop version %s\n' "$gui_version"
test "$gui_version" = "$version"
if [ "$kind" != archive ]; then
  test -x "$agent"
  test "$("$agent" version)" = "$version"
  test -f /usr/share/applications/org.custos.Desktop.desktop
  test -f /usr/lib/systemd/system/custos.service
fi

stage 'X11 tools'
case "$family" in
  apt) apt_install --no-install-recommends xvfb xdotool imagemagick dbus passwd fonts-dejavu-core util-linux ;;
  dnf)
    # Rocky's EPEL repository supplies the display probe tools. CUSTOS was installed before adding it.
    . /etc/os-release
    if [ "$ID" = rocky ]; then
      dnf -y install epel-release
    fi
    dnf -y --setopt=install_weak_deps=False install xorg-x11-server-Xvfb xdotool ImageMagick \
      dbus-daemon shadow-utils dejavu-sans-fonts util-linux
    ;;
  zypper)
    zypper --non-interactive install --no-recommends xorg-x11-server-Xvfb xdotool ImageMagick \
      dbus-1-daemon shadow dejavu-fonts util-linux
    ;;
  pacman)
    pacman -S --noconfirm --needed xorg-server-xvfb xdotool imagemagick dbus shadow ttf-dejavu util-linux
    ;;
esac
for probe in Xvfb xdotool runuser dbus-run-session; do
  command -v "$probe" >/dev/null || fail "The X11 test needs $probe, which is not on PATH."
done
useradd -m "$desktop_user"
install -d -m 700 -o "$desktop_user" "$work/runtime"

start_display() {
  local log=$1 display_file="$work/$1.display"
  stage 'start Xvfb'
  Xvfb -displayfd 3 -screen 0 1440x960x24 -nolisten tcp 3>"$display_file" >"$results/$log" 2>&1 &
  xvfb_pid=$!
  for attempt in {1..100}; do
    kill -0 "$xvfb_pid" || fail "Xvfb exited. See $log."
    [ ! -s "$display_file" ] || break
    sleep 0.1
  done
  test -s "$display_file" || fail "Xvfb did not provide a display."
  DISPLAY=":$(cat "$display_file")"
  export DISPLAY
  xdotool getdisplaygeometry
}

launch_window() {
  local log=$1
  shift
  window=
  runuser -u "$desktop_user" -- env XDG_RUNTIME_DIR="$work/runtime" LIBGL_ALWAYS_SOFTWARE=1 \
    dbus-run-session -- "$gui" "$@" >"$results/$log" 2>&1 &
  gui_pid=$!
  for attempt in {1..100}; do
    kill -0 "$gui_pid" || fail "The desktop process exited. See $log."
    window=$(xdotool search --onlyvisible --name '^CUSTOS$' 2>/dev/null | sed -n '1p') || true
    [ -z "$window" ] || break
    sleep 0.25
  done
  test -n "$window" || fail "The CUSTOS window did not appear. See $log."
  xdotool getwindowgeometry "$window"
}

capture_window() {
  local screenshot=$1 colors
  # Let the first rendered frame reach the X server before capturing it.
  sleep 1
  if command -v magick >/dev/null; then
    magick import -window "$window" "$results/$screenshot"
    colors=$(magick identify -format '%k' "$results/$screenshot")
  else
    import -window "$window" "$results/$screenshot"
    colors=$(identify -format '%k' "$results/$screenshot")
  fi
  [ "$colors" -gt 1 ] || fail "The CUSTOS window screenshot has no visible content."
}

start_display desktop-xvfb.log
stage 'launch demo'
launch_window desktop-gui.log --demo
capture_window desktop.png
stop_process "$gui_pid"
gui_pid=

if [ "${CUSTOS_COMPAT_GUI_AGENT:-0}" = 1 ]; then
  # Closing the display also removes any windows left by the demo session.
  stop_process "$xvfb_pid"
  xvfb_pid=
  stage 'start agent'
  export CUSTOS_DATA_DIR="$work/data"
  export CUSTOS_SOCKET="$work/custos.sock"
  test "$("$agent" version)" = "$version"
  "$agent" agent >"$results/desktop-agent.log" 2>&1 &
  agent_pid=$!
  for attempt in {1..100}; do
    kill -0 "$agent_pid" || fail "The service process exited. See desktop-agent.log."
    [ ! -S "$CUSTOS_SOCKET" ] || break
    sleep 0.25
  done
  test -S "$CUSTOS_SOCKET" || fail "The service socket did not appear."
  timeout 30 "$agent" status

  start_display desktop-connected-xvfb.log
  stage 'launch with agent'
  launch_window desktop-connected-gui.log
  for attempt in {1..50}; do
    if grep -F 'Interface connected:' "$results/desktop-agent.log" | grep -F "user $desktop_user," >/dev/null; then
      break
    fi
    sleep 0.2
  done
  grep -F 'Interface connected:' "$results/desktop-agent.log" | grep -F "user $desktop_user,"
  capture_window desktop-connected.png
  if cmp -s "$results/desktop.png" "$results/desktop-connected.png"; then
    fail "The demo and connected screenshots are identical."
  fi
fi

stage passed
