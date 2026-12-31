#!/bin/bash
exec bash "$(cd "$(dirname "$0")" && pwd)/publish.sh" win-x64 "$@"
