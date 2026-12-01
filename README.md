# Hado-Board

Pizarra digital para Windows, pensada para dibujar con lápiz (Wacom, Surface, etc.). Un clon personal de Microsoft Whiteboard: lienzo grande, trazos suavizados y copiar el dibujo como imagen con un atajo.

## Características

- **Lápiz con presión**: el grosor responde a la presión y los trazos se suavizan al levantar el lápiz.
- **Resaltador** de punta rectangular, borrador y herramienta para mover el lienzo.
- **Fondos**: en blanco, cuadrícula, puntos o líneas, con varios colores (la transición entre colores es suave).
- **Lienzo grande** con zoom y desplazamiento.
- **Copiar como PNG** al portapapeles (todo el dibujo, con su fondo) y pegarlo donde quieras.
- **Deshacer / rehacer**.
- **Actualización automática**: al abrir, la app busca una versión nueva en los Releases de este repositorio y se ofrece a actualizarse.

## Instalación

1. Ve a la sección **[Releases](../../releases)** de este repositorio.
2. Descarga `HadoBoard-Setup.exe` de la última versión y ejecútalo.

No necesitas instalar nada más: la app incluye todo lo que usa.

> Windows puede mostrar el aviso *"Windows protegió su PC"* porque el instalador no está firmado. Pulsa **Más información → Ejecutar de todas formas**.

**Requisitos:** Windows 10 (1809 o superior) o Windows 11, de 64 bits (x64).

## Uso

| Acción | Cómo |
|---|---|
| Dibujar | Lápiz, o mouse |
| Cambiar herramienta | Barra superior: Lápiz, Resaltador, Borrador, Mover |
| Desplazar el lienzo | Rueda del mouse, herramienta **Mover**, clic derecho + arrastrar, o botón lateral del lápiz + arrastrar |
| Zoom | `Ctrl` + rueda |
| Deshacer / rehacer | `Ctrl+Z` / `Ctrl+Y` |
| Copiar el dibujo como PNG | `Ctrl+C` o el botón **Copiar PNG** |
| Cambiar fondo | Selector de fondo y colores en la barra superior |

> El dibujo **no se guarda** al cerrar la aplicación. Copia o guarda el PNG antes de salir. El tipo y el color de fondo sí se recuerdan.

## Compilar desde el código

Necesitas:

- Visual Studio 2022 con la carga de trabajo *Desarrollo de escritorio de .NET*.
- El paquete `Microsoft.WindowsAppSDK` en su versión **experimental** (el `InkCanvas` de WinUI 3 solo existe en esa versión) y `Microsoft.Graphics.Win2D`.

Pasos:

1. Abre la solución en Visual Studio.
2. Selecciona el perfil de ejecución **Unpackaged** y la plataforma **x64**.
3. Pulsa F5.

Para generar la versión distribuible:

```
dotnet publish -c Release -r win-x64 --self-contained true -p:Platform=x64
```

El instalador se arma con [Inno Setup](https://jrsoftware.org/isinfo.php) a partir de esa carpeta.

## Publicar una nueva versión

1. Sube `<Version>` en el `.csproj` y `AppVersion` en el script de Inno Setup.
2. Publica, compila el instalador y deja el archivo con un nombre que termine en `Setup.exe`.
3. Crea un Release en GitHub con la etiqueta de la versión (por ejemplo `v1.4.2`) y sube el instalador.

Las instalaciones existentes detectarán la versión nueva al abrirse.

## Notas

Proyecto personal. Usa una versión experimental del Windows App SDK, así que puede haber errores.
