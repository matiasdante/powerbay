# Cómo contribuir a PowerBay

¡Gracias por querer ayudar! PowerBay es un reproductor de música para Windows con un core en C++20 y una app en .NET 10 (Avalonia).
Esta guía resume cómo compilarlo, cómo proponer cambios y cómo reportar problemas. Si algo no queda claro, preguntá en
[Discussions](https://github.com/matiasdante/powerbay/discussions).

## Antes de empezar

- **Bug o idea chica:** abrí un [issue](https://github.com/matiasdante/powerbay/issues/new/choose) con la plantilla que corresponda.
- **Cambio grande** (una pantalla nueva, tocar el core, otro servicio en línea): abrí primero un issue o una discusión para acordar el enfoque antes de escribir código.
- **Primera vez:** buscá los issues con la etiqueta [`good first issue`](https://github.com/matiasdante/powerbay/labels/good%20first%20issue).
- Mirá [docs/architecture.md](docs/architecture.md) y [docs/integrations.md](docs/integrations.md): explican el diseño y por qué Spotify y TIDAL solo aportan metadatos.

## Compilar y correr

Requisitos: Windows 10/11 de 64 bits, [SDK de .NET 10](https://dotnet.microsoft.com/download), y, para el core, Visual Studio con la carga de trabajo de C++
(MSVC, CMake y Ninja) y [vcpkg](https://github.com/microsoft/vcpkg) clonado en `_work\vcpkg`.

```powershell
# 1. Core nativo (x64 o x86); en x64 corre también ctest
tools\build-core.cmd x64

# 2. App y pruebas de .NET
dotnet build src\PowerBay.App -c Release -p:Platform=x64
dotnet test PowerBay.slnx -c Release

# 3. Correr la app
dotnet run --project src\PowerBay.App -c Release -p:Platform=x64
```

Si solo vas a tocar la app y las pruebas de .NET (`src/PowerBay.Library`, `Playback`, `Streaming`), no necesitás compilar el core: `dotnet test PowerBay.slnx` alcanza.

Atajos útiles para probar a mano:

| Variable | Qué hace |
| --- | --- |
| `POWERBAY_DATA` | Usa otra carpeta de datos (un perfil descartable, sin tocar tu biblioteca). |
| `POWERBAY_NO_RESTORE=1` | No restaura la cola de la sesión anterior. |
| `POWERBAY_VOLUME=0.1` | Volumen inicial bajo. |
| `POWERBAY_NO_UPDATE_CHECK=1` | No consulta si hay una versión nueva. |

La música en línea necesita `yt-dlp.exe` en `tools\` junto al ejecutable (o en el `PATH`); no se versiona.

## Estilo del código

- **C#:** `Nullable` activado, `ImplicitUsings`, llaves y sangría como en el código vecino (4 espacios). Preferí lo que ya existe en el repo antes de agregar una clase o dependencia nueva.
- **C++:** C++20; el core expone solo una API en C (`core/include/powerbay.h`) y el hilo de audio nunca llama a .NET.
- **Textos de la interfaz:** el español es la clave. Todo texto nuevo va en `src/PowerBay.App/Translations.cs` con su versión en inglés y portugués.
- **Comentarios:** explicá el porqué, no el qué. El proyecto escribe comentarios y mensajes en español rioplatense; los identificadores van en inglés.
- **Seguridad:** nada de secretos en el repo (client secrets, tokens, `.pfx`). Lo que viene de la red (APIs, releases) se valida antes de usarlo.

## Pruebas

Todo cambio de lógica lleva su prueba (xUnit en `tests/`, ctest en `core/tests/`). Antes de abrir el PR:

```powershell
dotnet test PowerBay.slnx -c Release
```

El CI corre las mismas pruebas y compila el core: el PR tiene que quedar en verde.

## Ramas y pull requests

1. Hacé un fork (o una rama si tenés acceso) a partir de `main` actualizada.
2. Nombre de rama: `tipo/descripcion-corta`, por ejemplo `feat/cola-guardada` o `fix/yt-dlp-primera-sesion`.
3. Commits chicos y claros, con el prefijo de [Conventional Commits](https://www.conventionalcommits.org/es/): `feat:`, `fix:`, `docs:`, `ci:`, `chore:`, `test:`, `refactor:`. Una línea de resumen en español, en presente.
4. Abrí el PR contra `main` con la plantilla completa: qué cambia, por qué, cómo lo probaste y capturas si toca la interfaz.
5. Si el cambio es visible para quien usa la app, agregá una línea en la sección `[Sin publicar]` de [CHANGELOG.md](CHANGELOG.md).
6. Un PR, un tema. Si encontrás otra cosa en el camino, abrí otro issue.

No hagas push directo a `main` ni reescribas su historial.

## Reportar un bug

Usá la plantilla de [bug report](https://github.com/matiasdante/powerbay/issues/new?template=bug_report.yml). Lo que más ayuda:

- Versión de PowerBay (el nombre del instalador, `PowerBay-<versión>-x64-setup.exe`, o **Propiedades → Detalles** de `PowerBay.exe`) y de Windows.
- Pasos exactos para reproducirlo y qué esperabas que pasara.
- Si es de audio: formato y calidad del archivo, dispositivo de salida y modo (compartido o exclusivo).
- Si es de música en línea: la versión de `yt-dlp` (`tools\yt-dlp.exe --version`) y el mensaje que muestra la app.
- Capturas o un GIF si es visual.
- **Nunca** pegues client secrets, tokens ni el contenido de `library.db`.

Para vulnerabilidades de seguridad no abras un issue público: usá el aviso privado de seguridad de GitHub (pestaña Security → Report a vulnerability) o escribile al mantenedor por su perfil.

## Licencia

Al contribuir aceptás que tu aporte se publique bajo la [licencia MIT](LICENSE) del proyecto.
