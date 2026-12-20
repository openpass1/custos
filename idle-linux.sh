set -euo pipefail
test "$RUNNER_ENVIRONMENT" = github-hosted
test ! -e /usr/bin/custos-gui
arch=$(dpkg --print-architecture)
case "$arch" in
  amd64) sha=9d21a5ca9be8fb9783e2af9fc2d63d3246f477e42615352c28c47dc474da1027 ;;
  arm64) sha=ee0e540c44b637652717ea76de12edf52e039d9fa4272115c828e1e4f66bb6ca ;;
  *) exit 1 ;;
esac
pkg="custos-desktop_1.7.4_$arch.deb"
curl -fsSL --retry 3 -o "$pkg" "https://github.com/openpass1/custos/releases/download/client-v1.7.4/$pkg"
echo "$sha  $pkg" | sha256sum --strict -c
sudo apt-get update -qq
sudo apt-get install -y --no-install-recommends "./$pkg" xvfb xdotool fonts-dejavu-core dbus-x11
test "$(custos-gui --version)" = "1.7.4"
sudo systemctl is-active --quiet custos.service
agent=$(systemctl show -p MainPID --value custos.service)
Xvfb -displayfd 3 -screen 0 1440x960x24 -nolisten tcp 3>display.txt &
sleep 3
export DISPLAY=":$(cat display.txt)"
custos-gui >gui.log 2>&1 &
gui=$!
sleep 20
if ! xdotool search --onlyvisible --name 'CUSTOS' >/dev/null; then tail -30 gui.log; exit 1; fi
python3 idle-unix.py visible "$gui" "$agent"
sudo systemctl is-active --quiet custos.service
test "$agent" = "$(systemctl show -p MainPID --value custos.service)"
xdotool search --onlyvisible --name 'CUSTOS' >/dev/null
