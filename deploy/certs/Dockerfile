# Generates the local development TLS material (ADR-0013). Used by the `certs`
# service of deploy/docker-compose.yml.
FROM alpine:3.25
RUN apk add --no-cache openssl
COPY generate.sh /usr/local/bin/generate-certs
RUN chmod 0755 /usr/local/bin/generate-certs
ENTRYPOINT ["generate-certs", "/certs"]
