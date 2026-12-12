# Dynamic Island para Windows

Una píldora arriba en el centro de la pantalla que se expande al pasar el mouse. Hecha en C# WPF, gasta muy poca RAM (unos 10 MB plegada en el Administrador de tareas).

- **Música**: controla lo que suena en Windows (Spotify, navegador, etc.), con carátula, progreso y letra sincronizada de [LRCLIB](https://lrclib.net).
- **Calendario**: vista del mes.
- **Monitor del sistema**: CPU, RAM, red y las apps que más memoria usan.
- **Herramientas rápidas**: historial del portapapeles, Spotify, YouTube, Claude, captura de pantalla, calculadora, explorador, administrador de tareas, configuración y bloquear.
- Fondo con desenfoque de lo que hay detrás.

## Uso

Requiere Windows 10 2004 o posterior y el [.NET 10 SDK](https://dotnet.microsoft.com/download).

```
dotnet build -c Release
bin\Release\net10.0-windows10.0.19041.0\DynamicIsland.exe
```

Clic derecho sobre la isla: **Iniciar con Windows** o **Salir**.

Autoprueba: `DynamicIsland.exe --selftest` (código de salida 0 = todo bien).
