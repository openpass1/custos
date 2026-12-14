# Debian 12 supplies Dovecot 2.3. The application profile does not target 2.4.
FROM debian:bookworm-slim
RUN apt-get -o APT::Update::Error-Mode=any update \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
        mariadb-server-core mariadb-client php-cli php-mysql php-xml php-mbstring \
        dovecot-imapd dovecot-mysql libicu72 python3 \
    && rm -rf /var/lib/apt/lists/* \
    && useradd --uid 20000 --create-home lab \
    && install -d -o lab -g lab -m 0700 /sets /receipts
USER lab
