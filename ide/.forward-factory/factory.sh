#!/bin/sh
dll="${FORWARD_FACTORY_HOME:-$HOME/.forward-factory}/bin/ForwardFactory.dll"
if [ ! -f "$dll" ]; then
  # A failing hook would block every Copilot tool for a colleague who has not installed the factory.
  case "$1" in hook-*) echo '{}'; exit 0 ;; esac
  echo "Forward Factory is not installed on this machine. Ask the user to run its installer once."
  exit 1
fi
exec dotnet "$dll" "$@"
