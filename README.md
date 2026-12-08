# Aura Tech Bridge

Soporte técnico remoto **desde el teléfono** usando Claude Code con tu propia suscripción, sin instalar nada
en el equipo del cliente.

El técnico ejecuta un único archivo portable (`AuraBridge.exe` en Windows, `AuraBridge` en macOS) en el
equipo del cliente. En su teléfono Android escribe `aura` en Termux. Desde ese momento Claude Code, que corre
en el teléfono, puede diagnosticar y reparar el equipo: ver procesos, leer archivos, buscar errores, mirar la
pantalla, abrir programas y ejecutar comandos. Siempre pide confirmación antes de modificar algo.

```
┌──────────── Teléfono Android ────────────┐                ┌────────── Equipo del cliente ──────────┐
│ Termux → Debian (proot) → Claude Code     │  MCP por HTTP  │ AuraBridge (servidor MCP portable)      │
│ comando `aura` (descubre y empareja)      │ ─────────────► │ herramientas pc_* sobre ese equipo      │
└───────────────────────────────────────────┘ USB / Wi‑Fi /  └─────────────────────────────────────────┘
                                               túnel internet
```

## Por qué

- **Sin coste de API:** se usa Claude Code con la suscripción del técnico. No se llama a la API de Anthropic.
- **Nada permanente en el equipo del cliente:** un exe autocontenido (no necesita .NET) que se borra al
  terminar. No se instala Claude Code ni se copian credenciales al equipo.
- **Funciona en cualquier red:** cable USB, la misma Wi‑Fi o internet. Por internet el teléfono puede usar
  datos móviles y el PC su propia conexión.

## Cómo se conectan

| Vía | Cómo | Cuándo |
|---|---|---|
| Cable USB | Anclaje USB del teléfono (RNDIS/NCM) | Sin red común. El bridge baja la prioridad de ese adaptador para que el PC **no** gaste los datos del teléfono. |
| Wi‑Fi | `aura` busca el bridge en la red /24 | Teléfono y PC en la misma red |
| Internet | Túnel rápido de Cloudflare (`cloudflared` incrustado) | Redes distintas. El bridge muestra 4 palabras: `aura palabra-palabra-palabra-palabra` |

## Emparejamiento y seguridad

- Cada vez que arranca, el bridge muestra un **código de sesión** de 8 caracteres. `aura` lo pide una vez y lo
  cambia en `/pair` por un token aleatorio de 256 bits. Sirve cualquier teléfono, porque el exe no lleva
  secretos.
- 5 códigos incorrectos bloquean el emparejamiento hasta reiniciar el bridge.
- Cerrar la ventana del bridge invalida todos los tokens y cierra el túnel (`cloudflared` va en un Job Object
  y muere con el bridge).
- `/health` solo responde nombre y versión. Todo lo demás exige `Authorization: Bearer <token>`.
- Cada llamada a una herramienta queda registrada en `aurabridge-<fecha>.log`, junto al exe.
- Por Wi‑Fi o cable el tráfico va en HTTP plano dentro de la red local. Por el túnel va cifrado con HTTPS.

> Úsalo solo en equipos cuyo propietario lo autoriza. El bridge da control completo del equipo mientras
> está abierto.

## Herramientas MCP

| Herramienta | Qué hace | Modo |
|---|---|---|
| `pc_system_info` | SO, CPU, RAM, discos, usuario | ambos |
| `pc_top_processes` | Procesos que más RAM o CPU usan | ambos |
| `pc_list_dir`, `pc_read_file`, `pc_search` | Explorar, leer y buscar (regex) en archivos | ambos |
| `pc_screenshot` | Captura de todos los monitores (solo Windows) | ambos |
| `pc_edit_file`, `pc_write_file` | Modificar archivos | full |
| `pc_open` | Abrir programas, archivos o URLs **como el usuario** (sin elevación) | full |
| `pc_run` | Ejecutar PowerShell (Windows) o zsh (macOS) | full |

Por defecto arranca en modo `full`. Con `--mode diagnose` solo permite lectura.

## Uso

### En el equipo del cliente

- **Windows:** doble clic en `AuraBridge.exe`. Pide permisos de administrador porque los necesita para
  proteger los datos del teléfono en el anclaje USB.
- **macOS:** doble clic en `iniciar.command`. Elige el binario de Apple Silicon o Intel, quita la cuarentena y
  lo firma ad‑hoc, así que no hace falta una firma de Apple de pago. No incluye `pc_screenshot`.

Opciones: `--port 8765`, `--host 0.0.0.0`, `--mode diagnose|full`, `--no-tunnel`.

### En el teléfono (una sola vez)

1. Instalar **Termux** (F‑Droid) y copiar `aura-install.sh` al teléfono.
2. `bash ~/storage/downloads/aura-install.sh`. Instala Debian (proot), Claude Code (instalador oficial), las
   instrucciones `CLAUDE.md` para Claude y el comando `aura`, y deja Aura como pantalla de inicio de Termux.
3. `aura login` para iniciar sesión en Claude con tu cuenta.

> Claude Code no tiene binario nativo para Android y en Termux no se instala con `npm`. Por eso corre dentro
> de Debian con `proot-distro`. Ocupa unos 1,8 GB.

### En cada servicio

```
aura                       # busca el bridge por cable y por Wi‑Fi
aura 192.168.1.50          # IP concreta
aura palabra-palabra-...   # por internet, con las palabras que muestra el bridge
```

Luego escribe el código de sesión y habla con Claude: *"mira la pantalla"*, *"por qué va lento"*,
*"abre el bloc de notas"*…

## Compilar

Requisitos: .NET 10 SDK y los binarios de `cloudflared` en `vendor/`. No se versionan; se descargan de
[cloudflare/cloudflared releases](https://github.com/cloudflare/cloudflared/releases) y conviene verificar su
hash:

```
vendor/cloudflared.exe             (windows-amd64)
vendor/cloudflared-darwin-arm64    (extraído del .tgz)
vendor/cloudflared-darwin-amd64    (extraído del .tgz)
```

```
pwsh ./build-dist.ps1
```

Genera en `dist/`:

- `AuraBridge.exe`: Windows x64, un solo archivo autocontenido.
- `AuraBridge-mac/`: binarios Apple e Intel, `iniciar.command` y LEEME.
- `aura-install.sh`: instalador del teléfono, con `phone/aura` y `phone/CLAUDE.md` incrustados.

## Estructura

```
src/AuraBridge/     servidor MCP (ASP.NET minimal API, .NET 10, un solo Program.cs)
phone/aura          comando del teléfono: descubrimiento, emparejamiento, arranque de Claude
phone/install.sh    plantilla del instalador de Termux
phone/CLAUDE.md     reglas para Claude: todo vive en el equipo remoto, confirmar antes de modificar, privacidad
mac/iniciar.command lanzador de macOS
build-dist.ps1      compila Windows y macOS y arma dist/
```

## Estado

Probado de extremo a extremo en Windows 11 con dos teléfonos Android (arm64) por cable USB, Wi‑Fi y túnel.
La versión para macOS compila y genera binarios Mach‑O válidos, pero aún no se ha probado en un Mac real.

## Licencia

[MIT](LICENSE). Se entrega "tal cual", sin garantía.
