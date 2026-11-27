#!/bin/sh
set -eu
JAVA_OPTS="-Xmx256m -Duser.home=${TMPDIR:?Private document scratch is required}"
export JAVA_OPTS
exec /opt/verapdf/verapdf "$@"
