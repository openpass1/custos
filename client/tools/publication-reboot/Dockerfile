FROM ubuntu:24.04 AS guest
ENV DEBIAN_FRONTEND=noninteractive
RUN apt-get -o APT::Update::Error-Mode=any update && apt-get install -y --no-install-recommends \
        systemd-sysv udev linux-image-virtual initramfs-tools busybox-initramfs kmod e2fsprogs util-linux mount \
        python3 libstdc++6 libssl3t64 libicu74 zlib1g tzdata \
    && rm -r /var/lib/apt/lists/* \
    && python3 -I -c 'import sqlite3' \
    && printf 'MODULES=list\nCOMPRESS=gzip\nRESUME=none\n' >/etc/initramfs-tools/conf.d/zz-custos-lab \
    && printf 'virtio_pci\nvirtio_blk\next4\n' >>/etc/initramfs-tools/modules \
    && set -- /lib/modules/* && test "$#" -eq 1 && version="${1##*/}" \
    && mkinitramfs -o /initrd.lab "$version" \
    && mv "/boot/vmlinuz-$version" /kernel.lab \
    && truncate -s 0 /etc/machine-id \
    && groupadd --system --force admin && useradd --uid 20000 --user-group --groups admin --create-home lab \
    && chmod 1777 /tmp \
    && install -d -m 0700 /state /first /second

COPY --chmod=0755 custos /opt/custos/
COPY --chmod=0644 7z.so libe_sqlite3.so /opt/custos/
COPY --chmod=0644 probe.py verify.py ipc.py /probe/
COPY --chmod=0755 guest.sh /usr/local/libexec/custos-power-lab
COPY --chmod=0644 custos-power-lab.service /etc/systemd/system/
RUN mkdir -p /etc/systemd/system/multi-user.target.wants \
    && ln -s /dev/null /etc/systemd/system/serial-getty@ttyS0.service \
    && ln -s ../custos-power-lab.service /etc/systemd/system/multi-user.target.wants/

# Build a regular filesystem image with no loop devices, host mounts or elevated Docker privileges.
FROM ubuntu:24.04 AS pack
RUN apt-get -o APT::Update::Error-Mode=any update && apt-get install -y --no-install-recommends e2fsprogs
COPY --from=guest / /rootfs/
RUN mkdir /out \
    && mv /rootfs/kernel.lab /out/kernel && mv /rootfs/initrd.lab /out/initrd \
    && truncate -s 2G /out/root.img \
    && mkfs.ext4 -q -m 0 -L CUSTOS_OS -d /rootfs /out/root.img \
    && chmod 0644 /out/*

FROM scratch
COPY --from=pack /out/ /
