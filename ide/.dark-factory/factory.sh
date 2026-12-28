#!/bin/sh
dll="${DARK_FACTORY_HOME:-$HOME/.dark-factory}/bin/DarkFactory.dll"
if [ ! -f "$dll" ]; then
  # A failing hook would block every Copilot tool for a colleague who has not installed the factory.
  case "$1" in hook-*) echo '{}'; exit 0 ;; esac
  echo "Dark Factory is not installed on this machine. Ask the user to run its installer once."
  exit 1
fi
exec dotnet "$dll" "$@"
