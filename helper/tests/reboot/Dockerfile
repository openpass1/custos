FROM ubuntu:24.04 AS guest
ENV DEBIAN_FRONTEND=noninteractive
RUN apt-get update && apt-get install -y --no-install-recommends \
      systemd-sysv udev linux-image-virtual initramfs-tools busybox-initramfs kmod lvm2 e2fsprogs util-linux mount tar \
      libstdc++6 libssl3t64 zlib1g python3 openssl sudo openssh-server openssh-client iproute2 \
    && rm -r /var/lib/apt/lists/* \
    && printf 'MODULES=list\nCOMPRESS=gzip\nRESUME=none\n' >/etc/initramfs-tools/conf.d/zz-custos-lab \
    && printf 'virtio_pci\nvirtio_blk\next4\ndm_mod\ndm_snapshot\n' >>/etc/initramfs-tools/modules \
    && set -- /lib/modules/* && test "$#" -eq 1 && version="${1##*/}" \
    && modinfo -k "$version" dm_snapshot >/dev/null \
    && mkinitramfs -o /initrd.lab "$version" \
    && mv "/boot/vmlinuz-$version" /kernel.lab \
    && install -d -m 0700 /etc/custos /etc/custos/helper.d /var/lib/custos-lab \
    && ln -sf /dev/null /etc/systemd/system/ssh.service \
    && ln -sf /dev/null /etc/systemd/system/ssh.socket \
    && truncate -s 0 /etc/machine-id

COPY --chmod=0600 custos-helper-2.0.0-linux-x64.* custos-helper-2.0.1-linux-x64.* test-pin install.py /var/lib/custos-lab/
COPY --chmod=0755 guest.sh /usr/local/libexec/custos-reboot-lab
COPY --chmod=0644 custos-reboot-lab.service /etc/systemd/system/
RUN mkdir -p /etc/systemd/system/multi-user.target.wants \
    && ln -s /dev/null /etc/systemd/system/serial-getty@ttyS0.service \
    && ln -s ../custos-reboot-lab.service /etc/systemd/system/multi-user.target.wants/

# Populate a regular ext4 image in a separate build stage. No host mount, chroot or privileged container.
FROM ubuntu:24.04 AS pack
RUN apt-get update && apt-get install -y --no-install-recommends e2fsprogs
COPY --from=guest / /rootfs/
RUN mkdir /out \
    && mv /rootfs/kernel.lab /out/kernel \
    && mv /rootfs/initrd.lab /out/initrd \
    && truncate -s 2G /out/root.img \
    && mkfs.ext4 -q -m 0 -d /rootfs /out/root.img \
    && chmod 0644 /out/*

FROM scratch
COPY --from=pack /out/ /
