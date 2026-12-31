FROM ubuntu:24.04 AS guest
ENV DEBIAN_FRONTEND=noninteractive
RUN apt-get update && apt-get install -y --no-install-recommends \
      systemd-sysv udev linux-image-virtual initramfs-tools busybox-initramfs kmod lvm2 e2fsprogs util-linux mount tar \
      libstdc++6 libssl3t64 zlib1g python3 libseccomp2 openssl sudo openssh-server openssh-client iproute2 zstd \
    && /usr/bin/python3 -I -S -c 'import sqlite3, ctypes; ctypes.CDLL("libseccomp.so.2"); assert hasattr(sqlite3.Connection, "deserialize")' \
    && printf 'MODULES=list\nCOMPRESS=gzip\nRESUME=none\n' >/etc/initramfs-tools/conf.d/zz-custos-lab \
    && printf 'virtio_pci\nvirtio_blk\next4\ndm_mod\ndm_snapshot\n' >>/etc/initramfs-tools/modules \
    && set -- /lib/modules/* && test "$#" -eq 1 && version="${1##*/}" \
    && modinfo -k "$version" dm_snapshot >/dev/null \
    && if [ "$(uname -m)" = aarch64 ]; then \
         if ! grep -qx CONFIG_PCI_HOST_GENERIC=y "/boot/config-$version"; then \
           modinfo -k "$version" pci_host_generic >/dev/null || exit 1; \
           echo pci_host_generic >>/etc/initramfs-tools/modules || exit 1; \
         fi; \
         if ! grep -qx CONFIG_FW_CFG_SYSFS=y "/boot/config-$version" && ! modinfo -k "$version" qemu_fw_cfg >/dev/null 2>&1; then \
           apt-get install -y --no-install-recommends "linux-modules-extra-$version" && modinfo -k "$version" qemu_fw_cfg >/dev/null; \
         fi; \
       fi \
    && rm -r /var/lib/apt/lists/* \
    && mkinitramfs -o /initrd.lab "$version" \
    && mv "/boot/vmlinuz-$version" /kernel.lab \
    && install -d -m 0700 /etc/custos /etc/custos/helper.d /var/lib/custos-lab \
    && ln -sf /dev/null /etc/systemd/system/ssh.service \
    && ln -sf /dev/null /etc/systemd/system/ssh.socket \
    && truncate -s 0 /etc/machine-id

# Direct ARM boot needs an Image, which may be compressed in the distribution package.
RUN if [ "$(uname -m)" = aarch64 ]; then \
      case "$(od -An -tx1 -N4 /kernel.lab | tr -d ' \n')" in \
        1f8b*) gzip -dc /kernel.lab >/kernel.raw && mv /kernel.raw /kernel.lab ;; \
        28b52ffd) zstd -dc /kernel.lab >/kernel.raw && mv /kernel.raw /kernel.lab ;; \
      esac && test "$(od -An -tx1 -j56 -N4 /kernel.lab | tr -d ' \n')" = 41524d64 \
        || { echo "Expected an ARM64 kernel Image for direct boot" >&2; exit 1; }; \
    fi
COPY --chmod=0600 custos-helper-2.0.0-linux-*.* custos-helper-2.0.1-linux-*.* test-pin install.py /var/lib/custos-lab/
COPY --chmod=0755 guest.sh /usr/local/libexec/custos-reboot-lab
COPY --chmod=0644 custos-reboot-lab.service /etc/systemd/system/
RUN mkdir -p /etc/systemd/system/multi-user.target.wants \
    && ln -s /dev/null /etc/systemd/system/serial-getty@ttyS0.service \
    && ln -s /dev/null /etc/systemd/system/serial-getty@ttyAMA0.service \
    && ln -s ../custos-reboot-lab.service /etc/systemd/system/multi-user.target.wants/

# Populate a regular ext4 image in a separate build stage. No host mount, chroot or privileged container.
FROM ubuntu:24.04 AS pack
RUN apt-get update && apt-get install -y --no-install-recommends e2fsprogs
COPY --from=guest / /rootfs/
RUN mkdir /out \
    && mv /rootfs/kernel.lab /out/kernel \
    && mv /rootfs/initrd.lab /out/initrd \
    && truncate -s 2560M /out/root.img \
    && mkfs.ext4 -q -m 0 -d /rootfs /out/root.img \
    && chmod 0644 /out/*

FROM scratch
COPY --from=pack /out/ /
