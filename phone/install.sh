#!/data/data/com.termux/files/usr/bin/bash
# Instalador de Aura Tech Assistant para Termux (F-Droid).
# Uso: bash ~/storage/downloads/AuraBridge/aura-install.sh
set -euo pipefail

say() { printf '\n\033[1;36m==> %s\033[0m\n' "$1"; }

if [ ! -d /data/data/com.termux/files/usr ]; then
  echo "Ejecutar dentro de Termux."; exit 1
fi

say "1/6 Actualizando Termux (puede tardar varios minutos)"
export DEBIAN_FRONTEND=noninteractive
apt-get update -y
apt-get -y -o Dpkg::Options::=--force-confnew full-upgrade
apt-get install -y proot-distro curl net-tools

say "2/6 Instalando Debian (~300 MB)"
if ! proot-distro login debian -- true 2>/dev/null; then
  proot-distro install debian
fi

say "3/6 Instalando Claude Code dentro de Debian"
proot-distro login debian -- bash -c '
  set -e
  export DEBIAN_FRONTEND=noninteractive
  apt-get update -qq
  apt-get install -y -qq curl ca-certificates git >/dev/null
  [ -x ~/.local/bin/claude ] || curl -fsSL https://claude.ai/install.sh | bash
  grep -q "local/bin" ~/.bashrc || echo "export PATH=\$HOME/.local/bin:\$PATH" >> ~/.bashrc
  mkdir -p ~/soporte
  ~/.local/bin/claude --version
'

say "4/6 Instrucciones de soporte (CLAUDE.md)"
proot-distro login debian -- bash -c 'cat > ~/soporte/CLAUDE.md' <<'__CLAUDE_MD__'
@@CLAUDE_MD@@
__CLAUDE_MD__

say "5/6 Comando aura"
cat > "$PREFIX/bin/aura" <<'__AURA__'
@@AURA@@
__AURA__
chmod 755 "$PREFIX/bin/aura"

# Abrir Termux = abrir Aura. AURA_NO_AUTO=1 lo desactiva para una sesión.
if ! grep -q 'aura-autostart' "$HOME/.bashrc" 2>/dev/null; then
  cat >> "$HOME/.bashrc" <<'__RC__'
# aura-autostart
if [ -z "${AURA_NO_AUTO:-}" ] && [ -z "${AURA_STARTED:-}" ]; then
  export AURA_STARTED=1
  aura || echo "Escribe 'aura' para reintentar."
fi
__RC__
fi

# Icono en la pantalla de inicio si está instalado Termux:Widget.
mkdir -p "$HOME/.shortcuts"
printf '#!/data/data/com.termux/files/usr/bin/bash\nexport AURA_STARTED=1\naura\nexec bash\n' > "$HOME/.shortcuts/Aura"
chmod 755 "$HOME/.shortcuts/Aura"

say "6/6 Limpieza"
rm -f "$HOME/.aura/key"   # clave fija de versiones anteriores: ya no se usa

cat <<'__FIN__'

Instalación terminada.

  1. Escribe:  aura login   e inicia sesión con tu cuenta de Claude (solo la primera vez; /exit al terminar).
  2. En el PC: copia AuraBridge.exe y ábrelo (doble clic, acepta el aviso de administrador).
  3. En el teléfono abre Termux: Aura busca el PC y te pide el CÓDIGO DE SESIÓN que muestra el PC.

__FIN__
