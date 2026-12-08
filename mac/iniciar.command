#!/bin/bash
# Arranca AuraBridge en macOS eligiendo el binario del chip (Apple o Intel).
# Uso (Terminal):  bash /ruta/a/AuraBridge-mac/iniciar.command
cd "$(dirname "$0")" || exit 1

case "$(uname -m)" in
  arm64) BIN=AuraBridge-apple ;;
  *)     BIN=AuraBridge-intel ;;
esac

# Sin firma de Apple: quitar la cuarentena y firmar localmente (gratis) la primera vez.
xattr -dr com.apple.quarantine . 2>/dev/null
chmod +x "$BIN"
codesign --verify "$BIN" 2>/dev/null || codesign --force --sign - "$BIN"

echo "Si macOS pregunta por conexiones entrantes, pulsa Permitir."
exec "./$BIN" "$@"
