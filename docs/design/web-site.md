# Un sitio web en Antril

Lo que hay para escribir un sitio completo en Antril: páginas, cuentas, base de datos, documentos, correo y https. El punto de partida es la plantilla:

```
larva new Web-Site Tienda
cd Tienda
larva build project.queen
.\bin\Tienda.exe
```

## Qué usa cada parte

| Parte | Espacio de nombres | Librería |
| --- | --- | --- |
| Servidor http y https, varios certificados por nombre, cierre ordenado | `System.Web.Server` (`HttpServer`, `CertificateStore`) | System.Web.Server |
| Rutas, formularios, archivos subidos, cookies, archivos estáticos, proxy | `System.Web.Server` (`WebApp`, `WebForm`, `StaticFiles`, `Proxy`) | System.Web.Server |
| Sesiones, contraseñas, antifalsificación, límite de pedidos | `System.Web.Server` (`SignIn`, `PasswordHasher`, `Antiforgery`, `RateLimiter`, `DataProtector`) | System.Web.Server |
| Páginas | archivos `.weave` y `App.RenderPage` | System.Core |
| SQLite y PostgreSQL | `System.Data` | System.Data |
| Markdown propio (`ForOwn`) y de visitantes (`ForVisitors`) | `System.Text.Markdown` | System.Text.Markdown |
| Código con colores, con las gramáticas de las extensiones de VS Code | `System.Text.Highlighting` (`Highlighter`, `Theme`) | System.Text.Highlighting |
| Correo | `System.Net.Mail` | System.Net.Mail |
| Cliente http y https | `System.Net` (`HttpClient`) | System.Core |
| Hashes, AES-GCM, ECDSA | `System.Security.Cryptography` | System.Core |
| gzip y zip | `System.IO.Compression` | System.Core |
| Procesos con límite de tiempo y de memoria | `System.Diagnostics` (`Process`) | System.Core |
| Correr como servicio de Windows | `System` (`ProgramHost`), o `HttpServer.Run(nombre)` | System.Core |

System.Core está siempre. Las otras se enlazan cuando el código las nombra; no hace falta declararlas en `project.queen`. Cada una depende solo de System.Core.

## Mostrar código y tipos

El sitio no necesita el compilador adentro: se lo pregunta a `larva`, con `Process.Run` y `JsonValue`.

- `larva tokens archivo.ant` da las partes de un texto como las lee el lexer del lenguaje, con su clase (`keyword`, `type`, `string`, `comment`...). Sirve para colorear y para revisar un programa antes de compilarlo. El texto no tiene que compilar. Los lugares se cuentan en bytes de UTF-8, igual que un `str`.
- `larva types --json --public` da los tipos con su declaración, su documentación, sus bases y sus miembros. Con `--lib X.dll` agrega una librería, con `--lang` cambia el lenguaje en que se escriben.
- `larva show Tipo` da el código de un tipo.

Conviene guardar las respuestas: cada pregunta arranca un proceso.

## Límites

- **Solo en Windows:** https, AES-GCM, ECDSA y lo que se apoya en ellos, que son las sesiones, las cookies protegidas y la antifalsificación. En otro sistema lanzan `PlatformNotSupportedException`. El servidor http, los archivos y los procesos andan también en Linux.
- **Un índice fuera de rango en un array o un `str` termina el programa**, y no se puede atrapar. En un servidor eso corta todos los pedidos. `List` sí lanza `IndexException`. Todo índice que salga de un pedido se valida antes.
- **HTTP/2 no está.** El servidor habla HTTP/1.1.
