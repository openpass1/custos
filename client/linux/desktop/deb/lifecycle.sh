#!/bin/sh
set -eu

unit=custos.service
unit_path=/usr/lib/systemd/system/$unit
enable_link=/etc/systemd/system/multi-user.target.wants/$unit
program=/usr/lib/custos-desktop/agent/custos
state_dir=/var/lib/custos-desktop
install_marker=$state_dir/new-install

# x86-64-v2 adds these CPU flags to the original x86-64 baseline. Linux calls SSE3 "pni".
check_runtime_cpu() {
  case "$(uname -m)" in x86_64|amd64) ;; *) return 0 ;; esac
  awk '
    BEGIN { count = split("cx16 lahf_lm popcnt pni ssse3 sse4_1 sse4_2", required) }
    /^flags[[:space:]]*:/ {
      seen = 1
      for (i = 1; i <= count; i++) if (!index(" " $0 " ", " " required[i] " ")) missing = 1
    }
    END { exit !(seen && !missing) }
  ' /proc/cpuinfo || { echo "CUSTOS on x64 requires an x86-64-v2 CPU (including SSE4.2 and POPCNT)." >&2; return 1; }
}

path_exists() {
  [ -e "$1" ] || [ -L "$1" ]
}

clear_install_marker() {
  rm -f -- "$install_marker"
  rmdir -- "$state_dir" 2>/dev/null || true
}

external_unit() {
  for path in /etc/systemd/system.control /run/systemd/system.control /run/systemd/transient \
      /etc/systemd/system /run/systemd/system /usr/local/lib/systemd/system; do
    if path_exists "$path/$unit"; then
      printf '%s\n' "$path/$unit"
      return 0
    fi
  done
  return 1
}

external_agent() {
  external_unit >/dev/null || path_exists /opt/custos || path_exists /usr/local/bin/custos
}

systemd_running() {
  [ -d /run/systemd/system ]
}

package_unit_loaded() {
  fragment=$(systemctl show --property=FragmentPath --value "$unit" 2>/dev/null) || return 1
  [ -n "$fragment" ] && [ "$(readlink -f -- "$fragment")" = "$unit_path" ] \
    && systemctl show --property=ExecStart --value "$unit" 2>/dev/null | grep -F "path=$program " >/dev/null
}
