#!/bin/bash
# scenarios/run.sh [NN]: run one scenario or all, in order, sharing one work folder.
cd "$(dirname "$0")" || exit 1
for d in ${1:-0}*/; do bash "$d/run.sh" || exit 1; done
