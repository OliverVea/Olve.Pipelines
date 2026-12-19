# harness-base: the single init container of every v2 step pod ("design B").
#
#   /bin/busybox, /bin/sh ...   static busybox (musl build): sh, wget, tar, gzip, cp
#   /opt/olve/lib/              glibc loader + libs the bun --compile (bun-linux-x64) binary needs
#   /opt/olve/zstd/             zstd (musl) with its loader and libzstd, to unpack zstd step archives
#   /opt/olve/bin/olve-init     entrypoint: fetch the step archive + input.json into the shared emptyDir
#
# Stable across commits: the per-commit step binary is NOT in this image; olve-init downloads it
# from Garage via a pre-signed GET. Both bases are pinned by digest so the build is reproducible.
# See harness/README.md for the env contract and the pod template.

FROM debian:trixie-slim@sha256:353279db7fe205451ab3aaf24621c31ce51c344b72fc8a1e9e8003dc03833747 AS glibc
RUN mkdir -p /out/lib \
 && cp -L /lib64/ld-linux-x86-64.so.2 \
          /lib/x86_64-linux-gnu/libc.so.6 \
          /lib/x86_64-linux-gnu/libpthread.so.0 \
          /lib/x86_64-linux-gnu/libdl.so.2 \
          /lib/x86_64-linux-gnu/libm.so.6 \
          /out/lib/ \
 && chmod 0755 /out/lib/*

FROM alpine:3.25@sha256:deacde40308b959536d03736c06b3d40e090189155a25fe244ec5c606cf9dc2e AS zstd
RUN apk add --no-cache zstd \
 && mkdir -p /out \
 && cp -L /usr/bin/zstd /usr/lib/libzstd.so.1 /lib/ld-musl-x86_64.so.1 /out/

FROM busybox:1.38-musl@sha256:d08c8fa1bd2ff48a2e28bab531d5076edf66eed42730a526557206210ebe529c
LABEL org.opencontainers.image.source="https://github.com/OliverVea/Olve.Pipelines"
COPY --from=glibc /out/lib/ /opt/olve/lib/
COPY --from=zstd /out/ /opt/olve/zstd/
COPY --chmod=0755 olve-init /opt/olve/bin/olve-init
ENTRYPOINT ["/opt/olve/bin/olve-init"]
