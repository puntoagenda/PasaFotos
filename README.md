# PasaFotos

Pasa fotos y videos del iPhone a tu PC por **Wi-Fi** o por **cable USB**, con
análisis de daños en tres niveles (incluido el audio de los videos) y
comprobación de integridad SHA-256 de todo lo que se descarga.

- **iPhone**: app nativa en SwiftUI + SwiftPM, pensada para compilarse con
  [xtool](https://github.com/xtool-org/xtool) (incluido en `tools/xtool`).
- **Windows**: app de escritorio en C# / .NET 10 (WPF) + núcleo reutilizable
  con las pruebas automáticas.

## Estructura

```
PasaFotos/
├── ios/PasaFotos/              App iPhone (fuente Swift + configuración xtool)
│   ├── Package.swift
│   ├── xtool.yml
│   ├── Support/Info.plist
│   └── Sources/PasaFotos/      App, servidor HTTP, analizadores, interfaz
├── pc/
│   ├── PasaFotos.Core/         Cliente del protocolo, descubrimiento, USB, transferencia
│   ├── PasaFotos.Core.Tests/   Pruebas con un iPhone simulado (10 pruebas)
│   ├── PasaFotosPC/            App de Windows (WPF)
│   └── dist/win-x64/           Ejecutable único publicado (PasaFotosPC.exe)
├── tools/
│   ├── xtool                   xtool 1.26.0 (Linux x86_64)
│   └── usb/LEEME.txt           Qué copiar aquí para la conexión por cable
└── README.md
```

## Usar la app de Windows

1. Ejecuta `pc/dist/win-x64/PasaFotosPC.exe` (no necesita instalar .NET).
2. En el iPhone abre PasaFotos y pulsa **Iniciar servidor** (se abre solo al
   entrar, tras conceder el permiso de Fotos).
3. En el PC pulsa **Buscar por Wi-Fi** y luego **Conectar**; o escribe la
   dirección que muestra el iPhone (`http://192.168.x.x:8765`).
4. Si quieres usar **cable USB**, sigue `tools/usb/LEEME.txt` (copiar
   `idevice_id.exe` e `iproxy.exe` junto al ejecutable) y pulsa
   **Conectar por USB**.
5. Elige los archivos (se marcan todos al cargar), el nivel de análisis, la
   carpeta de destino (por defecto `Imágenes\PasaFotos`) y pulsa
   **Transferir seleccionados**.

La lista se puede filtrar por tipo (fotos/videos) y buscar por nombre.
Cada fila muestra su estado: preparando, analizando, descargando %,
verificando, completado, omitido por dañado o error.

### Opciones

| Opción | Qué hace |
| --- | --- |
| Analizar antes de transferir | Pide al iPhone que analice el archivo antes de descargarlo |
| Omitir los archivos dañados | Si el análisis encuentra errores, no se descarga (queda anotado en el registro) |
| Nivel Ligero | Contenedor, cabeceras y primera muestra de video y audio. Muy rápido |
| Nivel Normal | Decodifica la imagen/video completos y todo el audio: detecta truncados, frames ilegibles, saturación, silencios largos |
| Nivel Estricto | Además: clics y offset DC en el audio, silencios internos (>0,5 s), desfase audio/video (>250 ms), diferencia de duración, huecos/saltos de timestamps del video y todas las imágenes del contenedor |

Aunque se desactive el análisis, **siempre** se comprueba que el tamaño y el
SHA-256 de lo descargado coincidan con los del archivo original del iPhone.

### Reintentos

- Corte de red a mitad de descarga → se reanuda con `Range` (hasta 6 veces).
- SHA-256 incorrecto o error de red grave → se vuelve a empezar (hasta 3 intentos).
- Si el archivo del iPhone cambia entre medias → se detecta y se reinicia.
- Los archivos se escriben en un `.part` y solo se renombran tras verificar.
- Nombres repetidos → `nombre (1).ext`, nunca se sobrescribe nada.

El registro de la derecha va marcando con ✔, ✘, ↻, ⚠ cada incidencia.
**Cancelar** detiene al terminar la parte en curso; los archivos ya
completados quedan en la carpeta de destino.

## Compilar y probar la parte Windows

Requisitos: .NET SDK 10 (en Linux hay que añadir `-p:EnableWindowsTargeting=true`,
la app WPF solo se ejecuta en Windows).

```bash
cd pc

# Pruebas del núcleo (10 pruebas contra un iPhone simulado)
dotnet run --project PasaFotos.Core.Tests

# Ejecutable único autocontenido para Windows x64
dotnet publish PasaFotosPC/PasaFotosPC.csproj -c Release -r win-x64 \
  --self-contained true -p:EnableWindowsTargeting=true \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:DebugType=none -o dist/win-x64

# Copiar el LEEME de USB al lado del ejecutable
mkdir -p dist/win-x64/tools/usb && cp ../tools/usb/LEEME.txt dist/win-x64/tools/usb/
```

`dotnet publish` genera `pc/dist/win-x64/PasaFotosPC.exe` (≈130 MB, no
requiere instalar nada en el PC). Copia la carpeta `tools/usb` al lado del
ejecutable si vas a usar el cable.

### Pruebas automáticas

`PasaFotos.Core.Tests` levanta un servidor HTTP simulado que implementa el
mismo protocolo que la app iOS y verifica: sondeo y listado paginado,
direcciones manuales, transferencia limpia, archivo dañado detectado y
omitido (o no), SHA-256 incorrecto con reintento, corte de red con
reanudación mediante `Range`, nombres duplicados, elemento inexistente y
análisis desactivado.

## Compilar la app de iPhone con xtool

> Importante: la compilación **no se ha podido hacer en este entorno** porque
> xtool necesita iniciar sesión con una cuenta de Apple y descargar `Xcode.xip`
> (~10 GB) para obtener el SDK de Swift para iOS. El código se ha revisado a
> mano y su sintaxis está comprobada con `swiftc -parse`, pero no se ha
> compilado ni ejecutado en un iPhone real.

Requisitos: Linux x86_64, una cuenta de Apple (vale una gratuita) y espacio en
disco para Xcode.xip y la toolchain.

```bash
./tools/xtool setup          # guía interactiva: login Apple + Xcode.xip + SDK
cd ios/PasaFotos
../../tools/xtool dev        # compila e instala en el iPhone conectado por USB
# o bien, para generar un .ipa:
../../tools/xtool dev build --ipa
```

- Bundle ID: `com.pasafotos.app` (cámbialo en `xtool.yml` si te da
  conflicto con el tuyo; con cuenta gratuita la firma caduca a los 7 días).
- Permisos declarados en `Support/Info.plist`: Fotos, red local y Bonjour
  (`_pasafotos._tcp`).
- El servidor abre el primer puerto libre de 8765 a 8776 y se anuncia por
  Bonjour con el nombre `PasaFotos-<nombre>-<sufijo>`.

## Compilar sin cuenta de Apple (GitHub Actions)

En un PC Linux no se puede compilar sin una cuenta de Apple: xtool necesita el
SDK de iOS, que solo viene dentro de Xcode, y Xcode solo se descarga desde
Apple iniciando sesión (la toolchain de Swift para Linux no trae la librería
estándar de iOS). La autenticación de xtool (`xtool auth`) solo hace falta
para **firmar** e instalar, no para compilar.

La forma de compilar sin cuenta de Apple es usar un **runner macOS de GitHub
Actions** (los runners macOS ya traen Xcode y el SDK de iOS). El repositorio
incluye `.github/workflows/ios-build.yml`, que genera el proyecto con
**XcodeGen** a partir de `ios/PasaFotos/project.yml`, compila con
`xcodebuild CODE_SIGNING_ALLOWED=NO` usando el Xcode del runner (Xcode 26.6 /
SDK de iOS 26.5 en la primera ejecución real) y sube un `.ipa` **sin firmar**
junto con el registro de compilación como artefacto.

Este flujo **ya se ejecutó con éxito** en el repositorio privado
`https://github.com/puntoagenda/PasaFotos`: el código Swift compiló y el
`.ipa` sin firmar está en la raíz de este proyecto como
`dist/PasaFotos-sin-firmar.ipa`.

> Nota: el workflow incluía también un trabajo con xtool en el runner macOS,
> pero el binario de xtool se quedaba colgado en el runner y se descartó. La
> compilación se hace solo con XcodeGen + xcodebuild.

Para usarlo en otro repositorio:

```bash
cd PasaFotos
git init && git add . && git commit -m "PasaFotos"
# crea un repositorio (vacío) en GitHub y sube el proyecto
git remote add origin https://github.com/TU-USUARIO/PasaFotos.git
git push -u origin main
```

Después, en GitHub: pestaña **Actions → «Compilar app iOS (sin cuenta de
Apple)» → Run workflow**. Cuando acabe, el `.ipa` sin firmar y el registro de
compilación quedan en **Artifacts** de la ejecución (también se ejecuta en
cualquier push que toque `ios/PasaFotos`).

Notas:

- **Instalar en el iPhone**: iOS solo ejecuta apps firmadas por Apple. El
  `.ipa` sin firmar no se puede instalar tal cual en un iPhone normal; hay que
  firmarlo antes con una cuenta de Apple (vale una gratuita) con Sideloadly,
  AltStore, o `xtool auth` + `xtool install` desde un Mac/Linux. Excepciones:
  TrollStore o jailbreak, solo en versiones de iOS concretas.
- **Sin GitHub**: en un Mac con Xcode (aunque no tengas Apple ID) se puede
  ejecutar `xtool dev build --configuration release` dentro de `ios/PasaFotos`
  para obtener el `.app` sin firmar. Otra opción es conseguir un `Xcode.xip`
  de alguien y hacer en este PC `xtool sdk install Xcode.xip` seguido de
  `xtool dev build -c release` (sin `--sign`).
- La licencia de Xcode de Apple lo autoriza solo en hardware Apple; el runner
  macOS de GitHub lo es, mientras que compilar en Linux queda en un terreno
  gris.

## Cómo funciona

### Protocolo (HTTP/1.1, JSON, sin dependencias)

| Método y ruta | Descripción |
| --- | --- |
| `GET /api/info` | Nombre, modelo, versión, puerto y `background: "foreground-only"` |
| `GET /api/assets?offset=0&limit=200&kind=photo\|video` | Lista paginada de la fototeca |
| `POST /api/assets/{id}/prepare` | Exporta el original (o versión editada) a la caché temporal del iPhone y calcula SHA-256 |
| `GET /api/assets/{id}/meta` | Datos del archivo preparado (409 si no lo está) |
| `POST /api/assets/{id}/analyze` con `{"level":"light\|normal\|strict"}` | Informe de análisis |
| `GET /api/assets/{id}/download` | Descarga con `Range`, `ETag` y cabecera `X-Content-SHA256` |
| `DELETE /api/assets/{id}/cache` | Libera la copia temporal del iPhone |

Los identificadores de PhotoKit contienen `/`, así que se codifican por
componente (`%2F`). Las fotos editadas usan la versión a tamaño completo si
existe.

### Flujo de cada archivo

1. El PC pide `prepare`: el iPhone exporta el original a su carpeta temporal,
   lo cifra-hashea (SHA-256) y devuelve tamaño y hash.
2. Si el análisis está activado, `analyze` decodifica y revisa el archivo.
3. El PC descarga a `archivo.ext.part` con reanudación `Range`.
4. Verifica tamaño + SHA-256; si no coincide, borra y reintenta.
5. Renombra al nombre final sin sobrescribir y pide al iPhone liberar la caché.

## Limitaciones conocidas

- **Segundo plano en iOS**: al bloquear el iPhone o cambiar de app, iOS
  suspende la conexión. La app mantiene la pantalla encendida mientras el
  servidor está activo y solicita unos segundos de tiempo extra para cerrar
  la descarga en curso. Para transferencias grandes, deja PasaFotos abierta.
- **Sin cifrado**: el protocolo es HTTP en la red local (no usar en redes
  Wi-Fi públicas o ajenas).
- **USB**: requiere los binarios de libimobiledevice y el controlador de
  Apple; la canalización `iproxy` no se ha podido probar con un iPhone real.
- **No probado en dispositivo**: ni la app iOS (falta toolchain) ni la app
  WPF (hecha para Windows) se han ejecutado en este entorno; el núcleo .NET sí
  está cubierto por las pruebas automáticas contra un servidor simulado.
- **Sin icono**: la app usa el icono por defecto.
