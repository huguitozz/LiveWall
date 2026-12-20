# LiveWall — fondos de pantalla animados para Windows

Aplicación de escritorio (C# / .NET 8 / WPF + mpv) que reproduce un vídeo como fondo de pantalla, por detrás de los iconos del escritorio.

## Funciones

- **Biblioteca de vídeos**: añade vídeos con el botón o arrastrándolos a la ventana; doble clic para usarlos como fondo. Al pasar el ratón por una miniatura se previsualiza el vídeo (usa la copia ligera si existe; los vídeos pesados sin copia se quedan con la miniatura fija).
- **Programación por horas** (pestaña «Programación», desactivada por defecto): define franjas con hora de inicio exacta (24 h, con botones − y +) y el vídeo de cada una; cada franja dura hasta que empieza la siguiente y la última da la vuelta a medianoche. El botón «Día y noche» crea dos franjas (07:00 y 20:00) y puedes añadir tantas como quieras. Como alternativa, el modo **Rotación aleatoria** cambia de vídeo cada tantas horas como elijas (de 30 min a 72 h, con botones − y +) usando toda la biblioteca —o solo los vídeos que marques en «Elegir vídeos»— en orden aleatorio, sin repetir ninguno hasta que han salido todos (hay un botón «Cambiar ahora»). Se pone al día solo: al arrancar, al cambiar la hora y al salir de suspensión aplica la franja que toque o avanza la rotación los intervalos que hayan pasado (no hace falta tener el portátil encendido); si cambias el fondo a mano, se respeta hasta que empiece la siguiente franja.
- **Limpieza al quitar un vídeo**: al quitarlo de la biblioteca se borra todo rastro suyo en `%AppData%\LiveWall` (miniatura, copias optimizadas de cualquier perfil y los datos de FPS/resolución) y se retira de las franjas de la programación. Al arrancar también se limpian los restos de vídeos que ya no están en la biblioteca (si alguna unidad está desconectada no se borra nada, para no perder sus copias).
- **Fondos de ejemplo**: en la primera apertura tras una instalación nueva (no al actualizar) aparece un diálogo que ofrece añadir a la biblioteca los vídeos de la carpeta `Samples` (vienen dentro del instalador, sin depender de internet). Se copian a `%AppData%\LiveWall\ejemplos`, no se pone ninguno de fondo y al quitarlos de la biblioteca se borran del todo.
- **Temas de color** (Ajustes → General): Violeta (por defecto), Océano, Bosque, Atardecer y Medianoche. Cambian al instante los colores de toda la aplicación, el menú de la bandeja del sistema y el icono de la bandeja.
- **Segundo plano**: vive en la bandeja del sistema (cerrar la ventana no cierra el fondo). Inicia con Windows y arranca minimizada por defecto (se puede desactivar en Ajustes). El icono de la app (círculo con degradado violeta y triángulo de reproducción) es el mismo en la ventana, el instalador y la bandeja.
- **Pausa automática** (comprobada monitor a monitor y al instante, con eventos de ventana de Windows):
  - ventana maximizada o aplicación a pantalla completa (juegos, vídeo…),
  - sesión bloqueada,
  - opcionales (desactivadas por defecto): portátil funcionando con batería y modo de ahorro de batería de Windows (también «Mejor eficiencia energética»),
  - lista de programas ignorados.
- **Transición fluida**: al maximizar una ventana el vídeo se **pausa al instante en el último fotograma** sin descargarse de memoria, de modo que al volver al escritorio se reanuda sin mostrar el fondo de Windows.
- **Motor mpv**: el fondo se reproduce siempre con mpv, en un proceso separado y con decodificación por hardware (D3D11VA / DXVA2).
- **Rendimiento**: límite de FPS del vídeo (30 por defecto; también 60 o sin límite), reducción del vídeo a la resolución de la pantalla (activada por defecto), prioridad del proceso, frecuencia de comprobación, velocidad, un monitor o todos.
  - El límite de FPS **solo baja** la tasa: LiveWall lee antes los FPS reales del vídeo con mpv y aplica el filtro únicamente si superan el límite (un vídeo de 24 fps con límite 30 no se toca). Si no puede leerlos, no limita y lo anota en el log. Si no hay copia, el límite se aplica descartando fotogramas al presentarlos (sin filtro). Solo el recorte del modo «Extender» usa filtro, con `--hwdec=auto-copy-safe`; sin filtros, `--hwdec=auto-safe` (sin copia).
  - **Copia ligera**: con límite de FPS activo y un vídeo que lo supera, y/o con «Reducir el vídeo a la resolución de la pantalla» y un vídeo mayor que la pantalla, LiveWall prepara **una vez** una copia recodificada (en `%AppData%\LiveWall\cache`, máx. 8 copias; el original no se toca y las copias se hacen siempre desde él). Mientras se prepara suena el original y al terminar cambia solo a la copia, que se decodifica por hardware sin filtros ni copias a RAM. Si cambias de monitor o de resolución se prepara otra copia para el tamaño nuevo (y si el monitor nuevo es igual o mayor que el vídeo, se vuelve al original). El reescalado no se aplica con el ajuste «Centrar». Requiere un mpv con codificador x264; si no lo tiene, queda anotado en el log y se sigue con el original.
- **Reproducción**: silencio (por defecto; al quitarlo se recarga el fondo una vez)/volumen, ajuste de imagen (rellenar, ajustar, estirar, centrar), bucle continuo.
- Varios monitores, DPI alto, reanclaje automático si se reinicia el Explorador de Windows.
- Formatos: casi cualquier vídeo (MP4, MKV, WebM, AVI, MOV…).

## Instalación (usuarios finales)

No hace falta instalar .NET ni mpv: **todo va incluido** (runtime de .NET 8 y mpv.exe), funciona en Windows 10/11 de 64 bits.

- **Instalador**: ejecuta `LiveWall-Setup-1.5.0.exe` (se genera con `build-installer.bat`). Instala para el usuario actual, sin pedir permisos de administrador.
- **Portable**: copia la carpeta `publish` completa a cualquier PC y ejecuta `LiveWall.exe`.

## Cómo compilarla (desarrolladores)

Necesitas el **SDK de .NET 8** (https://dotnet.microsoft.com/download/dotnet/8.0) en Windows 10 u 11, **7-Zip** y conexión a internet la primera vez (se restauran los paquetes NuGet y se descarga mpv automáticamente).

```bat
cd LiveWall
dotnet run -c Release
```


Para generar la versión distribuible:

- `build.bat` → descarga mpv automáticamente y genera la carpeta `publish\` **autocontenida** (lleva dentro .NET 8 y mpv.exe). Requiere 7-Zip y conexión a internet.
- `build-installer.bat` → ejecuta `build.bat` y después genera `installer-output\LiveWall-Setup-1.5.0.exe` con **Inno Setup 6** (si no lo tienes, intenta instalarlo con `winget`; también puedes bajarlo de https://jrsoftware.org/isdl.php).

Los usuarios que reciban el instalador o la carpeta `publish` **no necesitan** el SDK, el runtime de .NET ni mpv.

## Rusty Files con el dock activado

1. En Rusty Files abre **Ajustes → Escritorio → Live wallpaper apps** y activa el interruptor (`desktop_live_wallpaper`). Si falta, actualiza Rusty Files a una versión que lo incluya. Así el escritorio muestra el vídeo detrás de sus iconos. Si usas Rusty Files como shell, también crea la capa que necesita LiveWall.
2. En **Dock** desactiva **Flat background** (`dock_opaque`) y ajusta la opacidad. Activa el cristal de Alt+Tab si también usas ese selector. Los paneles y submenús que Rusty Files dibuja opacos o con una imagen fija no pueden mostrar el vídeo en directo.
3. En LiveWall deja `Embed` en `Auto`. El menú de la bandeja ofrece **Rusty Files…** mientras se ejecuta. LiveWall no cambia los ajustes de otra aplicación.

Para comprobarlo, inicia el vídeo, abre el dock, Inicio, un menú contextual y un submenú y comprueba el movimiento en las zonas translúcidas. Maximiza una carpeta y restáurala para comprobar la pausa automática. Con dos monitores, comprueba cada uno por separado. En modo shell, arranca LiveWall antes de activar el interruptor y comprueba que al activarlo sale de «Esperando al escritorio».

## Datos y solución de problemas

Los ajustes y el log están en `%AppData%\LiveWall` (botón «Abrir carpeta de datos y log» en General):

- `settings.json`: todos los ajustes.
- `livewall.log`: anclaje al escritorio, cambios de estado, qué ventana tapa el fondo si pausa, carga del vídeo y un diagnóstico de cada anfitrión 3 s después de cargar.

Si el fondo no aparece o se pone por encima de los iconos, edita `settings.json` (con LiveWall cerrado) y cambia `"Embed"`:

- `"Auto"` (por defecto): detecta el escritorio clásico (Windows 10 / Windows 11 hasta 23H2) y el "raised" (Windows 11 24H2 o posterior) por la estructura de ventanas.
- `"Classic"`: fuerza el método de la capa WorkerW.
- `"Progman"`: fuerza el método para Windows 11 24H2 o posterior.

LiveWall necesita la carpeta `mpv` junto a `LiveWall.exe` (va incluida en el instalador). Si falta, no hay fondo animado y el motivo queda anotado en el log.

## Procesos (consumo de memoria)

LiveWall usa **dos procesos** para gastar poca memoria cuando solo está en segundo plano:

- `LiveWall.exe` (el que arranca con Windows): bandeja del sistema, gestor de fondos, programación, rotación y control de mpv. **No carga WPF.**
- `LiveWall.exe --ui`: la ventana de ajustes. Se lanza al abrirla (icono de la bandeja o doble clic) y **termina del todo al cerrarla**, así que libera toda su memoria. Hablan por una tubería con nombre (solo accesible para tu usuario); el proceso de fondo es el único que escribe `settings.json`.

Si algo fallara con este modo, pon `"SingleProcess": true` en `settings.json` (con LiveWall cerrado) o arranca con `LiveWall.exe --single`: todo vuelve a funcionar en un solo proceso, como antes.

## Cómo funciona (resumen técnico)

- El fondo es una ventana Win32 nativa **layered (alpha 255)** hija de `Progman`, justo debajo de `SHELLDLL_DefView` (los iconos) y por encima de la capa `WorkerW` de Explorer. En Windows 10 / 11 clásico es hija del `WorkerW` que aparece tras mandar `0x052C` a Progman.
- mpv se lanza en un **proceso separado** con `--wid=<hwnd>` (igual que mpv con `--wid`) y decodificación por hardware (`--hwdec=auto-safe`). Se controla en tiempo real mediante tubería con nombre (IPC JSON).
- Los hooks `SetWinEventHook` (primer plano, minimizar, mostrar/ocultar/cerrar, cambios de posición) disparan la comprobación al instante; un sondeo periódico queda de respaldo.

## Limitaciones conocidas

- Reproduce vídeo; no soporta fondos web/HTML ni interactivos.
- Con varios monitores hay un proceso mpv por monitor (más memoria); el ajuste «Solo el principal» lo evita.
- El anclaje al escritorio usa técnicas no documentadas de Windows y puede necesitar ajustes si Microsoft cambia el Explorador.
