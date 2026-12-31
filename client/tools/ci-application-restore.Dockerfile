ARG NEXTCLOUD_VERSION=32.0.5

# Debian 12 supplies Dovecot 2.3. The application profile does not target 2.4.
FROM debian:bookworm-slim AS base
RUN apt-get -o APT::Update::Error-Mode=any update \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
        mariadb-server-core mariadb-client php-cli php-mysql php-xml php-mbstring \
        dovecot-imapd dovecot-mysql libicu72 python3 \
    && rm -rf /var/lib/apt/lists/* \
    && useradd --uid 20000 --create-home lab \
    && install -d -o lab -g lab -m 0700 /sets /receipts
USER lab

# Exercise the agent's real local authorization. The container has no sudo, network or capabilities.
FROM base AS agent
USER root
RUN groupadd --system admin && usermod -a -G admin lab
USER lab

# Only the ARM64 recovery agent in the cross-architecture job uses QEMU.
# Do not register host binfmt handlers or add the emulator to either native job.
FROM debian:trixie-slim AS emulator
RUN apt-get -o APT::Update::Error-Mode=any update \
    && apt-get install -y --no-install-recommends qemu-user

FROM agent AS arm64-on-x64
USER root
RUN test "$(dpkg --print-architecture)" = amd64 \
    && dpkg --add-architecture arm64 \
    && apt-get -o APT::Update::Error-Mode=any update \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
        libc6:arm64 libgcc-s1:arm64 libstdc++6:arm64 libicu72:arm64 libssl3:arm64 zlib1g:arm64 \
    && rm -rf /var/lib/apt/lists/*
COPY --from=emulator /usr/bin/qemu-aarch64 /usr/local/bin/qemu-aarch64
USER lab

# Separate database/agent server. The app container shares only loopback and its own /work volume.
FROM agent AS profiles
USER root
RUN usermod -u 1000 lab && install -d -o lab -g lab -m 0700 /work /sets /receipts
USER lab

# Same signed profile and lab identity, with only PostgreSQL running at test time.
FROM profiles AS profiles-pg
USER root
RUN apt-get -o APT::Update::Error-Mode=any update \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends postgresql-common \
    && echo 'create_main_cluster = false' >> /etc/postgresql-common/createcluster.conf \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends postgresql-15 postgresql-client-15 \
    && rm -rf /var/lib/apt/lists/*
USER lab

# Ghost's production database family, with the matching mysql and mysqldump binaries.
# Ubuntu images can already have an account at the UID used by the application volume.
FROM ubuntu:24.04 AS profiles-mysql8
RUN apt-get -o APT::Update::Error-Mode=any update \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
        libicu74 libssl3t64 mysql-server-core-8.0 mysql-client-core-8.0 \
    && rm -rf /var/lib/apt/lists/* \
    && if ! getent passwd 1000 >/dev/null; then useradd --uid 1000 --create-home lab; fi \
    && groupadd --force --system admin && usermod -G admin "$(id -nu 1000)" \
    && install -d -o 1000 -g admin -m 0700 /work /sets /receipts
USER 1000

# Use the same pristine application code on both servers. Never run the Docker entrypoint.
FROM nextcloud:32.0.5-fpm@sha256:622ed3dd5d63a78c52c6879f98ef2fea9a6313a5e205189fc89b1412c893e732 AS nc-32.0.5
FROM nextcloud:32.0.15-fpm@sha256:778fa5d6648d8c47cd42d34b2f4b40a8549ce6d9d7d8c60b31898d3a58cb3c27 AS nc-32.0.15
FROM nc-${NEXTCLOUD_VERSION} AS distribution
FROM agent AS nextcloud
USER root
RUN apt-get -o APT::Update::Error-Mode=any update \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
        php-curl php-gd php-intl php-zip \
    && rm -rf /var/lib/apt/lists/*
COPY --from=distribution --chown=lab:lab /usr/src/nextcloud/ /nextcloud/
USER lab

# The worker initializes its own PostgreSQL cluster after the network is disconnected.
FROM nextcloud AS nextcloud-pg
USER root
RUN apt-get -o APT::Update::Error-Mode=any update \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends postgresql-common \
    && echo 'create_main_cluster = false' >> /etc/postgresql-common/createcluster.conf \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
        php-pgsql postgresql-15 postgresql-client-15 \
    && rm -rf /var/lib/apt/lists/*
USER lab
