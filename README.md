# benq-volume

Controla el **altavoz interno** de un monitor BenQ (no el volumen de Windows) desde el PC,
usando DDC/CI: el mismo canal por el que viaja la imagen (HDMI/DisplayPort).

- Código VCP `0x62`: volumen del altavoz
- Código VCP `0x8D`: silencio (1 = silenciado, 2 = con sonido)

Probado con un **BenQ EX2780Q** (rango de volumen 0–50) en Windows 11.

## BenQVolumen.exe — rueda de volumen del teclado → monitor

Pequeña app de bandeja del sistema que captura las teclas de volumen del teclado
(rueda, subir/bajar y silencio) y las envía al monitor en lugar de a Windows.

- **Automático** (por defecto): solo actúa cuando la salida de audio predeterminada de
  Windows es el BenQ **o la tele** (ver más abajo). Con otra salida (auriculares, etc.) la
  rueda controla Windows como siempre.
- **Siempre**: la rueda siempre controla el monitor.
- **Desactivado**: la rueda vuelve a controlar Windows.
- Indicador en pantalla (OSD) con el nivel, nítido con cualquier escalado de Windows.
- Opción **Iniciar con Windows** en el menú del icono.
- Busca el monitor por su identificador EDID (`BNQ`), así que da igual el orden de las pantallas.

### Tele TCL (Google TV) por la red

La tele TCL (que Windows llama «Beyond TV») **no responde a DDC/CI**, así que se controla con
el protocolo **Android TV Remote v2**, el mismo que usa la app mando de Google TV
(`TeleRemote.cs`). No necesita ADB.

- Menú del icono → **Emparejar tele…**: pide la IP de la tele y el código de 6 caracteres que
  aparece en pantalla. Solo hace falta una vez.
- Cuando la salida de audio de Windows es la tele, la app mantiene una conexión abierta (puerto
  6466). La rueda envía pulsaciones de subir/bajar (1 paso de 100 por clic) y la tecla de
  silencio envía el silencio de la tele. El OSD muestra el nivel que informa la propia tele.
- Si la tele no responde (apagada, otra IP…), la rueda vuelve a controlar Windows y se reintenta
  cada 10 s.
- La IP se guarda en `HKCU\Software\BenQVolumen\TvHost`. Conviene reservarla en el router; si
  cambia, basta con volver a emparejar.
- El certificado de cliente al que va ligado el emparejamiento está en el almacén de
  certificados del usuario (Personal), con el nombre «BenQVolumen - mando de la tele».
- Fijar el volumen a un valor concreto (mensaje `RemoteSetVolumeLevel`) no es fiable en esta
  tele, por eso solo se envían pulsaciones.

### Escuchar la tele en el PC (Bluetooth)

El PC puede hacer de altavoz Bluetooth de la tele (`TvAudio.cs`), también con los canales de TDT.
Es independiente de lo anterior: aquí el sonido va de la tele al PC.

- La tele tiene que estar vinculada con el PC por Bluetooth, con el nombre «Tele»
  (`TvBluetoothName` en `BenQVolumen.cs`).
- Menú del icono → **Escuchar la tele en el PC**: conecta y desconecta. Mientras está marcado,
  si se corta reintenta cada 20 s.
- **Ctrl + rueda** y **Ctrl + silencio** van directamente a la tele por la red (1 paso de 100 por
  clic, igual que arriba) y mueven su volumen Bluetooth, que es aparte del de sus altavoces.
  Si la tele no está emparejada por red, ajustan su canal en el mezclador de Windows (2 % por clic).
  Sin Ctrl, la rueda funciona como siempre. Si no se está escuchando la tele, Ctrl no cambia nada.
- Al abrir la app empieza desconectado a propósito, porque al conectarse la tele deja de sonar por
  sus altavoces. Para que arranque ya conectada: `BenQVolumen.exe /tele`.

Para otra tele cambia `TvMonitorTag` (identificador EDID) y `TvAudioTag` en `BenQVolumen.cs`.

### Compilar

No necesita instalar nada: usa el compilador de C# que trae Windows (.NET Framework 4.x).

```powershell
.\build.ps1
```

Genera `BenQVolumen.exe` en la misma carpeta.

## benq-volumen.ps1 — línea de comandos

```powershell
.\benq-volumen.ps1            # muestra el volumen actual
.\benq-volumen.ps1 25         # fija el volumen a 25
.\benq-volumen.ps1 +5         # sube 5 (-5 baja)
.\benq-volumen.ps1 mute       # silencia (unmute para quitarlo)
.\benq-volumen.ps1 -Monitor 1 # elige otro monitor por índice
```

## Requisitos

- Windows 10/11 (para escuchar la tele por Bluetooth, Windows 10 2004 o posterior).
- **DDC/CI activado** en el menú OSD del monitor.
- Si usas software de teclado (iCUE, G Hub…) que gestiona la rueda por su cuenta,
  puede que las teclas de volumen no lleguen a la app.

## Limitaciones: modos de audio (Escenario)

Los modos de sonido del menú (En directo/POP, Cine, Diálogos/Voz, Juego, Rock/Fiesta)
**no parecen controlables por DDC/CI** en el EX2780Q:

- MCCS no define ningún código estándar para modos o ecualizador de audio, y el monitor
  tampoco declara agudos/graves (`0x8F`/`0x91`).
- Se probaron los códigos propios de BenQ con más de dos valores declarados
  (`EA` = 0/1/3, `F2` = 0x14, `E9` = 1, `F8` = 0x0A, `F0` = 1): ninguno cambió el modo.
  El resto (`E2`, `E3`, `E7`, `E8`, `EF`, `F1`, `F4`–`F7`) solo admite 00/01.
- Estos códigos no se pueden leer: el monitor devuelve la respuesta de la consulta anterior.

Capabilities del monitor:

```
vcp(02 04 05 08 0B 0C 10 12 14(04 05 08 0B) 16 18 1A 52 60(0F 10 11 12) 62 86(01 02 05) 87
8D(01 02) AC AE B2 B6 C0 C6 C8 C9 CA(01 02) CC(...) D6(01 05) D8 DC(00 03 0B 0C 0E 0F 10 11 12 13 14)
DF E2(00 01) E3(00 01) E7(00 01) E8(00 01) E9(00 01 02 03) EA(00 01 02 03 04 05) EF(00 01)
F0(00 01 02) F1(00 01) F2(14 28 3C 50 64) F4(00 01) F5(00 01) F6(00 01) F7(00 01) F8(00 0A 14 1E) F9)
mccs_ver(2.2)
```

## Adaptarlo a otro monitor

En `BenQVolumen.cs` cambia `MonitorTag` (código de fabricante del EDID, p. ej. `DEL`, `GSM`, `AUS`)
y `AudioTag` (parte del nombre de la salida de audio), y recompila.
