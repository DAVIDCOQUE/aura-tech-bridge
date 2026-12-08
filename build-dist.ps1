# Genera dist\: AuraBridge.exe (portable, con el túnel dentro) + instalador del teléfono.
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot

dotnet publish src\AuraBridge -c Release -o out\build -nologo -v q -p:EnableCompressionInSingleFile=true -p:DebugType=none
if ($LASTEXITCODE) { throw "publish falló" }

New-Item -ItemType Directory -Force dist | Out-Null
Copy-Item out\build\AuraBridge.exe dist\ -Force

# macOS: binarios Apple e Intel + lanzador que elige el del chip, quita la cuarentena y firma localmente.
$mac = 'dist\AuraBridge-mac'
New-Item -ItemType Directory -Force $mac | Out-Null
foreach ($m in @(@{ Rid = 'osx-arm64'; Name = 'AuraBridge-apple' }, @{ Rid = 'osx-x64'; Name = 'AuraBridge-intel' })) {
    dotnet publish src\AuraBridge -c Release -r $m.Rid -o "out\$($m.Rid)" -nologo -v q -p:EnableCompressionInSingleFile=true -p:DebugType=none
    if ($LASTEXITCODE) { throw "publish $($m.Rid) falló" }
    Copy-Item "out\$($m.Rid)\AuraBridge" "$mac\$($m.Name)" -Force
}
[IO.File]::WriteAllText("$PWD\$mac\iniciar.command", ((Get-Content mac\iniciar.command -Raw) -replace "`r`n", "`n"))
@"
AURABRIDGE PARA MAC

1. Copia esta carpeta al Mac (si llegó como .zip, doble clic para descomprimirlo).
2. Abre la app Terminal, escribe "bash " (con espacio), arrastra iniciar.command a la ventana y pulsa Enter:
     bash ~/Downloads/AuraBridge-mac/iniciar.command
   No usar doble clic: un zip hecho en Windows pierde el permiso de ejecución.
3. Si macOS pregunta por conexiones entrantes: Permitir.
   Si dice que no puede verificar el desarrollador:
   Ajustes del Sistema > Privacidad y seguridad > Abrir de todas formas.
4. Muestra un CÓDIGO DE SESIÓN: escríbelo en el teléfono al abrir Termux.
5. Si macOS pide acceso de Terminal a Escritorio, Documentos o Descargas: Permitir.
Para cerrar: Ctrl+C o cerrar la ventana de Terminal.
"@ | Set-Content "$mac\LEEME.txt" -Encoding utf8

# Instalador de un solo archivo con aura y CLAUDE.md incrustados (finales de línea Unix).
$lf = { param($p) (Get-Content $p -Raw) -replace "`r`n", "`n" }
$installer = (& $lf phone\install.sh).
    Replace('@@AURA@@', (& $lf phone\aura).TrimEnd("`n")).
    Replace('@@CLAUDE_MD@@', (& $lf phone\CLAUDE.md).TrimEnd("`n"))
[IO.File]::WriteAllText("$PWD\dist\aura-install.sh", $installer)

@"
AURA TECH ASSISTANT

En cada PC:
  Copia AuraBridge.exe y ábrelo (doble clic, acepta el aviso de administrador).
  Muestra un CÓDIGO DE SESIÓN: el teléfono lo pide al conectarse. Caduca al cerrar.
  Solo lectura: AuraBridge.exe --mode diagnose

En un teléfono (una sola vez; sirve cualquier teléfono):
  1. Instala Termux desde F-Droid.
  2. Copia esta carpeta al teléfono en Descargas/AuraBridge.
  3. En Termux:  termux-setup-storage
                 bash ~/storage/downloads/AuraBridge/aura-install.sh
                 aura login
"@ | Set-Content dist\LEEME.txt -Encoding utf8

Get-ChildItem dist | Select-Object Name, @{ n = 'MB'; e = { [math]::Round($_.Length / 1MB, 1) } }
