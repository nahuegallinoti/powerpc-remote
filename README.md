# PowerPC

Encendé tu PC de escritorio desde el iPhone y usalo como **mouse, teclado, control multimedia y pantalla remota**.
Pensado para uso personal en la red de tu casa: no se publica en la App Store y no pasa nada por internet.

```
 iPhone (web app en la pantalla de inicio)          PC con Windows
┌──────────────────────────────┐   Wi-Fi / LAN   ┌──────────────────────────────┐
│ Mouse · Teclado · Pantalla · │ ◄─ HTTPS + WS ─►│ PowerPC.exe (bandeja)        │
│ Multimedia · PC              │                 │ SendInput · captura · energía │
└──────────────┬───────────────┘                 └──────────────▲───────────────┘
               │ abre el atajo "Encender PC"                    │ paquete mágico
               ▼                                                │ (Wake-on-LAN)
        App Atajos + app WOL ───────────────────────────────────┘
```

## Qué hace

| Pestaña | Funciones |
|---|---|
| **Control** | Mouse y teclado juntos. Trackpad: 1 dedo mueve, toque = clic, 2 dedos = scroll, toque con 2 = clic derecho, toque con 3 = clic medio, mantener = arrastrar. Botones Izq/medio/Der y un botón para ocultar el teclado y agrandar el trackpad. Teclado: escribe en vivo con el teclado del iPhone (acentos, ñ, emojis, dictado) y muestra en el iPhone la línea que vas escribiendo. Ctrl/Alt/Shift/Win (1 toque = una vez, 2 toques = fijo), flechas, F1–F12, atajos y acciones de ventanas. **Portapapeles compartido**: pegar en la PC lo copiado en el iPhone y copiar al iPhone lo de la PC. |
| **Pantalla** | Ves la pantalla de la PC (≈15 fps por la red local) y la manejás tocando: toque = clic ahí, mantener = clic derecho, arrastrar = arrastrar, pellizcar = zoom. Modo trackpad, modo rueda, teclado, varios monitores, 3 calidades. **Captura**: una foto de la pantalla a resolución completa para guardar en Fotos o compartir. En horizontal ocupa toda la pantalla. Mientras la mirás, el iPhone no se bloquea. |
| **Apps** | Abrir el navegador, el Explorador de archivos, Spotify (si está instalado), Configuración, YouTube y [las apps que agregues](#agregar-apps). **Abrir enlace en la PC**: el link que copiaste en el iPhone se abre en el navegador de la PC. Incluye trackpad y botones del mouse. |
| **Multimedia** | **Sonando ahora**: carátula, título, artista y app de lo que suena en la PC (Spotify, YouTube, etc.), con barra para adelantar o volver. Reproducir/pausar, anterior/siguiente, volumen real de Windows y silencio. Elegir la **salida de sonido** (auriculares, parlantes, monitor…) como en la lista de Windows, encender o apagar el **Bluetooth** de la PC y **conectar o desconectar** los auriculares o parlantes Bluetooth ya emparejados. |
| **Energía** | Bloquear, suspender, hibernar, reiniciar y apagar. **Temporizador**: suspender, apagar o apagar las pantallas en 15 min a 2 h (la PC avisa un minuto antes y se puede cancelar desde el iPhone o la bandeja). **Estado de la PC**: uso de procesador, memoria y disco, y hace cuánto está encendida. También permite apagar o encender las pantallas juntas o por separado, cambiar el **brillo, el contraste y el modo de color** de cada monitor y activar o desactivar su **HDR** (ver abajo) y consultar los datos de Wake-on-LAN. |
| **Encender** | Si la PC está apagada la app lo detecta y muestra un botón de encendido (ver [Encender](#encender-wake-on-lan)). |

## Stack y por qué

- **Agente en la PC: C# / .NET 10 (WinForms + Kestrel).** Acceso directo a Win32 (`SendInput`, GDI, energía), un solo `.exe` de ~0,4 MB, ícono en la bandeja, servidor HTTP/WebSocket integrado.
- **App del iPhone: web app instalable (PWA), HTML/CSS/JS sin dependencias**, servida por el propio agente.
  Una app nativa sin App Store obliga a tener una Mac y a re-firmarla cada 7 días; la PWA se instala desde Safari
  en un minuto, se ve a pantalla completa con su ícono y no caduca.
- **HTTPS con una CA local** que genera el agente: el iPhone la instala una vez y así la app funciona cifrada y
  **sin conexión** (service worker), que es lo que permite mostrar el botón de encender cuando la PC está apagada.
- **Pantalla:** JPEG por WebSocket con control de flujo (el teléfono pide el siguiente frame cuando terminó de dibujar), así nunca se acumula retraso; si la pantalla no cambia, no se reenvía.

## Instalación

### 1. En la PC (una vez)

Requisitos: Windows 10/11 y el [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
git clone https://github.com/nahuegallinoti/powerpc-remote.git
cd powerpc-remote
.\scripts\install.ps1
```

El instalador pide permisos de administrador y:
- compila y copia el agente a `%LOCALAPPDATA%\PowerPC`,
- crea la tarea programada **PowerPC Agent** que lo inicia al entrar a Windows (elevada, para poder controlar también ventanas de administrador),
- abre los puertos **7700/7701 solo para la red local** en el firewall,
- lo inicia y muestra la ventana **Vincular iPhone** (QR + PIN).

Opcional: `.\scripts\install.ps1 -DisableFastStartup` desactiva el *inicio rápido* de Windows, que en algunas placas impide encender por red.

### 2. En el iPhone (una vez)

1. Con el iPhone en el mismo Wi-Fi, escaneá el **QR** con la cámara → se abre la página de configuración.
2. **Descargar certificado** → Ajustes → General → VPN y gestión de dispositivos → instalar *PowerPC Local CA*.
   Después Ajustes → General → Información → Ajustes de confianza de certificados → activarlo.
3. **Abrir PowerPC** → Compartir → **Agregar a pantalla de inicio**.
4. Abrila desde el ícono e ingresá el **PIN** que muestra la PC.

> El puerto `7700` (http, sin cifrar) solo sirve la página de configuración y el certificado; la app, el control y la API funcionan únicamente por `https://…:7701`.

### Encender (Wake-on-LAN)

iOS **no permite** que una web, ni una app instalada por fuera de la App Store, envíe paquetes *broadcast* (Apple exige un permiso especial que solo da a apps publicadas). Por eso el encendido lo hace un **Atajo**, y el botón de PowerPC lo ejecuta:

1. Instalá gratis [Wake Me Up – Wake-on-LAN](https://apps.apple.com/app/wake-me-up-wake-on-lan/id1465416032) (o cualquier app WOL con acciones para Atajos, p. ej. WakeCast o RemoteBoot WOL).
2. Cargá tu PC con la **MAC** y el **broadcast** que muestra PowerPC en **Energía**.
3. En **Atajos** creá un atajo llamado **`Encender PC`** con la acción “Wake” de esa app. (Se puede cambiar el nombre en Ajustes ⚙︎ de PowerPC.)

Además, en la PC:
- **BIOS/UEFI:** activá *Wake on LAN* / *Power On By PCI-E* y desactivá *ErP / EuP Ready* si existe.
- **Placa de red** (Administrador de dispositivos → Ethernet → Opciones avanzadas): *Activar en Magic Packet* y *Reactivar en Magic Packet desde S5* → Habilitado.
- La PC tiene que estar **por cable** (el Wi-Fi casi nunca despierta una PC apagada).

**Recomendado:** en el router, reservá una IP fija para la PC (reserva DHCP). Si la IP cambia, la app del iPhone queda apuntando a la vieja.

### Agregar apps

En la PC abrí `%APPDATA%\PowerPC\config.json` y agregá una lista `Apps` con el nombre del botón y lo que abre
(la ruta de un `.exe` o de una carpeta, o una URI; en JSON cada `\` va doble). Aparecen en **Apps** al volver a abrirla, sin reiniciar nada:

```json
"Apps": [
  { "Name": "Discord", "Target": "discord://" },
  { "Name": "Steam", "Target": "steam://open/main" },
  { "Name": "VS Code", "Target": "C:\\Users\\vos\\AppData\\Local\\Programs\\Microsoft VS Code\\Code.exe" },
  { "Name": "Descargas", "Target": "C:\\Users\\vos\\Downloads" }
]
```

Las apps se abren con tu usuario normal (sin permisos de administrador), igual que si las abrieras desde el menú Inicio.
El iPhone solo puede elegir un botón de esta lista: no puede mandar rutas ni comandos propios.

### Pantallas por separado

Windows solo sabe apagar todas las pantallas juntas, y por DDC/CI muchos monitores no vuelven a prender.
Para apagar una sola, PowerPC deja de mandarle señal (como *Configuración → Pantalla → Desconectar esta pantalla*):
el monitor entra en reposo solo y las ventanas que tenía pasan a las otras pantallas. Al encenderla vuelve
con la misma posición, resolución y frecuencia. Si apagás la principal, otra pasa a ser la principal mientras tanto.
El cambio es temporal: si cerrás PowerPC o reiniciás la PC, todas las pantallas vuelven a la configuración normal.
Algunos televisores muestran "Sin señal" un rato en lugar de apagarse.

### Brillo y contraste

En **Energía → Imagen** hay un control de brillo y otro de contraste por cada pantalla encendida. Se cambian por DDC/CI,
el mismo canal que usan los botones del monitor, así que tiene que estar habilitado en su menú (suele venir así).
El monitor puede ignorar la orden según su modo de imagen: con **HDR activo** en Windows casi todos bloquean
los dos ajustes, y muchos también en el **modo de color sRGB**. La app avisa de los dos casos y, si el monitor
no aplica el cambio, el control vuelve al valor real. Para destrabarlo: apagá el HDR con el interruptor de esa
pantalla o elegí otro modo de color en el menú del monitor.

Debajo hay una lista con los **modos de color** que el propio monitor declara: sRGB, temperaturas de color
(5000 K, 6500 K, 9300 K…) y modos de usuario. Los que no son estándar aparecen como "Modo 0E (propio del monitor)",
porque cada fabricante les da su significado. Cada modo guarda su brillo y su contraste, así que los controles
pueden cambiar al elegir otro. La lista aparece unos segundos después de abrir la app por primera vez.

Las pantallas que soportan HDR tienen además un interruptor **HDR**, igual al de *Configuración → Pantalla → Usar HDR*.
Al cambiarlo el monitor queda en negro uno o dos segundos, y sus controles de brillo y contraste tardan unos
segundos más en actualizarse (en HDR y en SDR el monitor guarda valores distintos). A diferencia de apagar una
pantalla, este cambio sí queda guardado en Windows.
Las pantallas integradas de notebook no usan DDC/CI y no muestran estos controles.

## Seguridad

- Todo se queda en la red local; el firewall solo acepta conexiones de tu subred.
- **Vinculación:** el PIN de 6 dígitos solo funciona mientras la ventana **Vincular iPhone** está abierta en la PC (se cierra sola a los 10 min) y se bloquea tras 5 intentos fallidos. El teléfono recibe un token aleatorio de 192 bits. Bandeja → **Desvincular todos los dispositivos** genera PIN y token nuevos.
- **Cifrado:** el control, la pantalla y la API van solo por HTTPS; el puerto http se limita a la página de configuración.
- **Certificado acotado:** la CA local tiene *Name Constraints*: solo puede certificar esta PC, `*.local` y redes privadas (192.168/16, 10/8, 172.16/12). Aunque alguien robara su clave, no podría suplantar sitios de internet en tu iPhone.
- **Claves:** token, PIN y claves quedan en `%APPDATA%\PowerPC` (nunca en el repo), con acceso solo para tu usuario y SYSTEM, y las claves privadas cifradas con DPAPI.
- PowerPC corre elevado (para poder manejar también ventanas de administrador): el token del iPhone equivale a control total de la PC.
- Límites de Windows: la pantalla de bloqueo, Ctrl+Alt+Supr y los diálogos de UAC están en el “escritorio seguro” y no se pueden controlar de forma remota.

## Alcance

Funciona solo dentro de la red de tu casa, a propósito: la PC no queda expuesta a internet.

## Para jugar o ver video

La pantalla de PowerPC alcanza para manejar el escritorio. Para juegos o video fluido a 60 fps usá
[Sunshine](https://github.com/LizardByte/Sunshine) en la PC + [Moonlight](https://moonlight-stream.org) en el iPhone (ambos gratis); conviven sin problema con PowerPC.

## Estructura

```
agent/                 Agente de Windows (.NET 10)
  Program.cs           Arranque, instancia única
  Server.cs            HTTP/HTTPS + WebSockets (/ws control, /stream pantalla), API
  Input.cs             Mouse y teclado (SendInput, Unicode)
  Screen.cs            Captura GDI + cursor + JPEG
  Power.cs             Bloquear, suspender, apagar, reiniciar
  Apps.cs              Abrir programas (navegador, Explorador, Spotify, apps propias) sin elevar
  Display.cs           Apagar/encender pantalla (filtra micro-movimientos del mouse)
  Screens.cs           Apagar/encender cada monitor por separado (CCD API, sin guardar en Windows) y HDR
  Brightness.cs        Brillo, contraste y modo de color de cada monitor (DDC/CI, códigos VCP 0x10, 0x12 y 0x14)
  Audio.cs             Volumen y salida de sonido de Windows (Core Audio) y portapapeles
  Bluetooth.cs         Encender/apagar el Bluetooth de la PC (WinRT)
  NowPlaying.cs        Lo que suena en la PC: título, carátula, posición (WinRT, controles multimedia de Windows)
  SleepTimer.cs        Temporizador para suspender/apagar, con aviso en la bandeja
  SystemStats.cs       Uso de CPU, memoria y disco
  Certs.cs             CA local y certificado del servidor (se renueva si cambia la IP)
  Config.cs            Token, PIN, puertos (%APPDATA%\PowerPC\config.json)
  TrayApp.cs           Ícono de bandeja y ventana de vinculación (QR + PIN)
  wwwroot/             Web app del iPhone (embebida en el .exe)
scripts/
  install.ps1          Compila, instala, inicio automático, firewall
  uninstall.ps1        Desinstala (-Purge borra también configuración y certificados)
```

Desarrollo: `dotnet run --project agent` y abrí `http://localhost:7700/` en el navegador (con el mouse también funciona).

## Protocolo (por si querés extenderlo)

`/ws?t=TOKEN` recibe JSON:
`{t:"m",dx,dy}` mover · `{t:"a",x,y,mon}` posición absoluta (0–1) · `{t:"b",b:"left|right|middle",a:"click|down|up|double"}` ·
`{t:"s",dx,dy}` rueda · `{t:"x",s:"texto"}` escribir · `{t:"k",k:"enter",m:["ctrl"]}` tecla ·
`{t:"vol",v:0-100}` volumen · `{t:"mute",m:true}` silencio.

API (con `Authorization: Bearer TOKEN`): `GET /api/info`, `GET /api/volume`, `GET|POST /api/clipboard`, `POST /api/power/{lock|monitor_off|monitor_on|sleep|restart|shutdown|cancel}`,
`POST /api/apps/{id}` (los ids vienen en `apps` de `/api/info`), `POST /api/open {url}`,
`GET /api/media` (incluye `now`, lo que suena), `POST /api/media/seek {s}`, `GET /api/system` (uso y temporizador),
`POST /api/timer {action: sleep|shutdown|hibernate|monitor_off, minutes}`, `DELETE /api/timer`, `GET /api/screenshot?mon=N`,
`POST /api/screens/{id}/{off|on}` (los ids vienen en `screens` de `/api/info`).

`/stream?t=TOKEN` envía frames JPEG binarios; el cliente responde `"n"` por cada frame dibujado y puede mandar `{mon,w,q}` para cambiar monitor, ancho y calidad.

## Licencia

MIT
