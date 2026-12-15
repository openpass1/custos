FROM debian:bookworm-slim
# Standard packages in an isolated image. No service is installed on the runner.
RUN apt-get -o APT::Update::Error-Mode=any update \
    && echo 'slapd slapd/no_configuration boolean true' | debconf-set-selections \
    && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
        mariadb-server-core mariadb-client postgresql-15 slapd ldap-utils python3 \
    && rm -rf /var/lib/apt/lists/* \
    && useradd --uid 20000 --create-home lab
COPY --chmod=0444 worker.py /worker.py
USER lab
