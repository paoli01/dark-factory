#!/bin/sh
dll="${DARK_FACTORY_HOME:-$HOME/.dark-factory}/bin/DarkFactory.dll"
if [ ! -f "$dll" ]; then
  # Un hook en erreur bloquerait tous les outils de Copilot chez un collègue qui n'a pas installé l'usine.
  case "$1" in hook-*) echo '{}'; exit 0 ;; esac
  echo "Dark Factory is not installed on this machine. Ask the user to run its installer once."
  exit 1
fi
exec dotnet "$dll" "$@"
