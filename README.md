# PixelSigma

PixelSigma es una aplicación para Windows que permite diseñar escenas, mostrar
datos del sistema y enviar imágenes o video a pantallas USB compatibles.

El proyecto está desarrollado y probado principalmente para la pantalla
**GAME MAX Sigma 620** (`VID_43A8&PID_0E5E`, 240 × 320). Puede funcionar con
otros modelos de GAME MAX, pero probablemente requerirá adaptar el identificador
USB, la resolución, el protocolo de transporte y el formato de cada frame.

## Características

- Editor visual por capas para texto, datos, imágenes y video.
- Lecturas en vivo de CPU, GPU, RAM y almacenamiento.
- Previsualización de escenas en 240 × 320.
- Exportación y reproducción de video mediante FFmpeg.
- Transporte USB WinUSB/libusb y compatibilidad serie para modelos compatibles.
- Guardado automático de escenas y preferencias.
- Instalador MSI/EXE para Windows x64.

## Capturas

### Video Studio

![PixelSigma - Video Studio](docs/images/pixelSigma-video-studio.png)

### Datos

![PixelSigma - Datos](docs/images/pixelSigma-data.png)

### Estilo

![PixelSigma - Estilo](docs/images/pixelSigma-style.png)

## Requisitos

- Windows 10/11 x64.
- SDK de .NET 8 para compilar.
- Permisos de administrador para algunas lecturas de hardware.
- Controlador WinUSB/libusb para la pantalla.

Para instalar el ejecutable, usa el instalador generado o publica la
aplicación como self-contained. El instalador incluye el runtime de .NET 8,
`ffmpeg.exe` y `libusb-1.0.dll`.

## Compilar y probar

```powershell
dotnet restore .\PixelSigma.sln
dotnet test .\PixelSigma.sln -c Release
```

Para publicar una versión portable:

```powershell
dotnet publish .\PixelSigma\PixelSigma.csproj `
  -c Release `
  -r win-x64 `
  --self-contained true `
  -p:PublishSingleFile=false `
  -o .\artifacts\win-x64
```

## Crear el instalador

El script crea el MSI y el bootstrapper EXE. Requiere .NET 8 SDK, WiX 5,
Windows SDK y Visual Studio Build Tools 2022 con herramientas C++ x64.

```powershell
$env:PIXELSIGMA_SIGNING_PASSWORD = "contraseña-del-certificado-local"
Set-ExecutionPolicy -Scope Process Bypass
& .\Installer\build-installer.ps1
```

La contraseña solo se lee desde la variable de entorno y nunca se guarda en el
repositorio. Los archivos generados quedan en `Installer\Output`.

## Compatibilidad de hardware

La configuración actual está orientada al dispositivo GAME MAX Sigma 620
`VID_43A8&PID_0E5E` con resolución 240 × 320. El código también contiene rutas
para algunos identificadores serie y USB adicionales, pero no garantiza
compatibilidad con otros modelos GAME MAX.

Para adaptar PixelSigma a otro modelo, revisa:

- `VID`/`PID` y transporte USB o serie.
- Resolución y formato de frame.
- Orden de canales y tamaño esperado.
- Comandos de configuración específicos del modelo.

## Dependencias externas

PixelSigma usa paquetes .NET de NuGet y binarios externos incluidos en el
repositorio:

- `ffmpeg.exe` para decodificación y exportación de video.
- `libusb-1.0.dll` para el transporte USB.
- `LibreHardwareMonitorLib`, `LibUsbDotNet`, `System.IO.Ports` y
  `System.Management`.

Cada componente conserva sus propios términos de licencia. Revisa sus archivos
de licencia antes de redistribuir binarios.

## Licencia

El código de PixelSigma se publica bajo la licencia MIT. Consulta
[`LICENSE`](LICENSE).
