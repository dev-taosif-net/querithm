# A database server whose wall clock is not this machine's (activity monitor S11): containers share the host's clock, so
# libfaketime shifts what the server process reads (by $FAKETIME); the monotonic clock is left alone, so its own timeouts
# still work. Only the server binary is started that way: preloaded into the image's entrypoint script, bash hung.
# Development credentials only, opt-in (compose profile `monitor-extra`).
ARG BASE
FROM ${BASE}
ARG BINARY
ARG RUN_AS=root
USER root
RUN apt-get update \
 && apt-get install -y --no-install-recommends libfaketime \
 && rm -rf /var/lib/apt/lists/* \
 && ln -s "$(find /usr/lib -name libfaketime.so.1 | head -1)" /usr/local/lib/libfaketime.so.1 \
 && mv "${BINARY}" "${BINARY}.real" \
 && printf '#!/bin/bash\nexport LD_PRELOAD=/usr/local/lib/libfaketime.so.1 DONT_FAKE_MONOTONIC=1 FAKETIME_DONT_FAKE_MONOTONIC=1\nexec -a "%s" "%s.real" "$@"\n' "${BINARY}" "${BINARY}" > "${BINARY}" \
 && chmod 755 "${BINARY}"
USER ${RUN_AS}
