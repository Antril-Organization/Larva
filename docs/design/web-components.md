# Weave: componentes web de Larva — documento de diseño

> Estado: **fase 1 implementada** (ver §12); directivas del lenguaje y render en el servidor (ver §13). Fecha: 2026-12-11.
> **Weave** es el nombre de la tecnología: sus archivos son `.weave` (antes `.view`). Como las hormigas tejedoras, que arman el nido cosiendo hojas, una página se teje con componentes.
> Se apoya en el puente con JavaScript (`System.Web`, `js.*`, `larva polyglot build --lang js`; ver `polyglot.md`, incremento 9).

## 1. Resumen

El objetivo es hacer páginas web completas con Larva, sin escribir JavaScript. El código corre en WebAssembly y maneja el DOM. Como en Razor/Blazor, un componente es un archivo HTML con **código embebido**, pero el código puede estar escrito en **cualquier lenguaje de Larva**, no en uno solo:

```html
<!-- Counter.weave -->
@language antril

<section class="counter">
  <h2>{Title}</h2>
  <p class:high={Count > 10}>{Count} clicks</p>
  <button on:click={Count++}>+1</button>
  <button on:click={Reset()} disabled={Count == 0}>Reset</button>
</section>

@code {
	public:
		str Title { get; set; } = "Counter";
		i32 Count;

		Reset() { Count = 0; }
}
```

El mismo componente se puede escribir con `@language` de otro pack: las expresiones, los manejadores y el bloque `@code` en ese lenguaje, y el HTML y la estructura iguales.

Cada `.weave` **es una clase**: `Counter.weave` produce la clase `Counter`, que hereda de `Component`. En otro `.weave`, `<Counter Title="Visitas"/>` crea una instancia de esa clase. El comportamiento de una etiqueta depende de cómo está hecha la clase con ese nombre (§5): una vista, una vista con su clase de código (incluso en otro lenguaje), un componente escrito solo en código, o un componente exportado como elemento HTML propio.

## 2. Principios

1. **La estructura es de Larva; el código es del lenguaje.** La estructura es neutral: el HTML, los bloques `@if`/`@each`/`@switch`, los atributos especiales y las etiquetas de componentes. Lo que va dentro de `{...}` y de `@code` está en el lenguaje del archivo y lo compila **su language pack**. Larva no parsea ningún lenguaje.
2. **Compilado, no interpretado.** Cada `.weave` se convierte en una clase HIR que crea su DOM y lo actualiza. No hay plantillas leídas en tiempo de ejecución ni reflexión.
3. **Errores en el `.weave`.** Tanto los errores del pack como los de Larva señalan la línea y la columna del `.weave`, no las de un archivo generado.
4. **Los lenguajes se mezclan entre componentes.** Un componente en un lenguaje usa a otro escrito en otro, porque los dos son clases del mismo HIR.
5. **Costo bajo por evento.** Se evalúan los enlaces de un componente y las operaciones del DOM cruzan a JavaScript en un lote (§7.3).

## 3. El formato `.weave`

### 3.1 Estructura del archivo

Las directivas van al principio de una línea, fuera de los elementos. Hay dos clases:

- **Las de Weave**, iguales en cualquier lenguaje: `@language`, `@namespace`, `@code`, `@prelude`, `@style`, `@nowarn` y `@page`.
- **Las del lenguaje**, que declara su pack (§13.1). En Antril: `@import`, `@using` (lo mismo), `@inherits`, `@implements`, `@attribute` y `@typeparam`. Su texto es código del lenguaje y lo escribe el pack.

Una `@palabra` al principio de una línea que no es ninguna de ellas es un error (`WV0012`), no texto. Una @ en el texto se escribe `@@`.

| Directiva | Qué hace |
| --- | --- |
| `@language id` | El lenguaje de las expresiones y de los bloques de código, por id de pack (`antril`). Si falta, se usa el lenguaje del proyecto (el pack de sus fuentes); si el proyecto tiene varios, es obligatoria. |
| `@namespace App.Widgets` | El namespace de la clase. Por defecto, el del proyecto más las carpetas. |
| `@inherits Nombre` | La clase base, si no es `Component`; tiene que heredar de `Component`. (Del lenguaje.) |
| `@import X`, `@attribute [...]`, `@implements I`, `@typeparam T` | Del lenguaje (Antril): un import del archivo, un atributo de la clase, una interfaz, un parámetro de tipo. |
| `@prelude { ... }` | Código del lenguaje que va al principio del archivo generado, fuera de la clase: imports, alias. |
| `@code { ... }` | Miembros de la clase en el lenguaje: campos, propiedades, métodos, constructores. Puede haber varios, arriba o abajo del marcado. |
| `@style { ... }` | CSS del componente. Se limita a él con un atributo generado (`data-v-<hash>`). |
| `@nowarn WV0103 WV0105` | Las advertencias sobre el HTML que este archivo no quiere (§3.1.1). |
| `@page "/ruta/{Id}"` | Registra el componente como página del router (§9). |

Lo demás es HTML, leído como dice el estándar de WHATWG, simplificado:

- **Elementos sin contenido** (`<br>`, `<input>`, `<img>`): no llevan etiqueta de cierre, y `</br>` es un error.
- **Cierres que se pueden omitir**: `li`, `p`, `dt`, `dd`, `option`, `optgroup`, `tr`, `td`, `th`, `thead`, `tbody`, `tfoot`, `caption`, `colgroup`, `rt`, `rp`, `head`, `body` y `html` terminan cuando se abre algo que no va adentro (`<li>a<li>b`), cuando se cierra lo que los contiene o con la `}` de su bloque. Un componente siempre se cierra. Los demás elementos sin cerrar son un error (`WV0003`).
- **Un `<p>` con un elemento de bloque adentro** y su `</p>` después (`<p>a <div>b</div> c</p>`) se dibuja como está escrito. En un navegador, el HTML escrito así por un servidor se separa (ver §13).
- **Solo texto**: `script` y `style` van tal cual. En `textarea` y `title` se leen las referencias a caracteres, y en `title` también `{...}` y los bloques. `</scripts>` no cierra un `script`. El salto de línea que sigue a `<pre>` o `<textarea>` no cuenta.
- **Referencias a caracteres**: `&nbsp;`, `&copy;`, `&#233;`, `&#xE9;`, con los 2231 nombres del estándar (`Larva.Views/Data/entities.txt`). Un `&` que no empieza una es texto, y `?a=1&copy=2` en un atributo queda como está.
- **Comentarios**, `<!DOCTYPE>` y `<?...?>` no se dibujan. Sin cerrar son un error (`WV0013`).

#### 3.1.1 Advertencias sobre el HTML

Larva compara el HTML de la vista con los datos de HTML (`Larva.Views/Data/html.json`, generados de WHATWG, ARIA in HTML, webref y MDN). Lo que no coincide es una advertencia, no un error: la vista se compila igual. `@nowarn` con los códigos las calla en ese archivo.

| Código | Qué avisa |
| --- | --- |
| WV0101 | Un elemento que HTML no tiene (`<buton>`). |
| WV0102 | Un atributo que el elemento no tiene. |
| WV0103 | Un valor que no es del tipo del atributo: una palabra de una lista, un booleano con valor (`disabled="false"` deshabilita), un número, una URL, un idioma. |
| WV0104 | Un elemento o un atributo obsoleto (`<center>`, `align`). |
| WV0105 | Un elemento adentro de otro que no lo admite: un `<div>` en un `<p>`, un `<button>` en un enlace. |
| WV0106 | Un rol o un atributo `aria-*` que no existe, o un rol que el elemento no puede tener. |
| WV0107 | Un `for`, un `list` o un `aria-labelledby` que nombra un `id` que no está. |

Solo se dice lo que el archivo muestra. No se revisan los valores escritos en `{código}`, los componentes, los elementos con guion ni lo que hay dentro de `<svg>` y `<math>`. Tampoco se supone qué hay alrededor de un componente, ni qué contiene un `<template>`. WV0107 aparece solo en una página entera sin componentes, o cuando el archivo tiene un `id` casi igual. WV0105 aparece solo si el archivo no tiene errores.

### 3.2 Código embebido

Hay tres lugares donde va código del lenguaje, y Larva le dice al pack qué espera en cada uno:

| Lugar | Ejemplo | Qué es para el pack |
| --- | --- | --- |
| `{expr}` en el texto o en un atributo | `{Count}`, `{Format(Price)}`, `{Count > 10}` | Una **expresión** que se evalúa dentro de la instancia. Su tipo lo dice el pack. |
| `on:evento={...}` | `on:click={Count++}`, `on:click={Reset()}`, `on:input={Name = e.Value}` | Un **manejador**: sentencias que se ejecutan con la instancia, con el evento como `e` (`System.Web.Event`). |
| `@code`, `@prelude` | | **Miembros** de la clase y **declaraciones** del archivo. |

**Cómo encuentra Larva el final de un fragmento sin entender el lenguaje.** Cuenta llaves, paréntesis y corchetes, y salta los textos entre comillas y los comentarios. Las comillas, el escape y la forma de los comentarios los declara el pack en su manifiesto (§6.1). Por defecto son `"…"` y `'…'` con `\`, y `//` y `/* */`. Un lenguaje con otra forma de agrupar (por indentación, por ejemplo) escribe sus bloques `@code` entre llaves de Larva y adentro usa sus propias reglas.

### 3.3 Atributos especiales

| Forma | Qué hace |
| --- | --- |
| `title={expr}` | El atributo toma el valor. Si es `bool`, el atributo está o no está; si es `null`, se quita. |
| `class="a {expr}"` | Texto con expresiones. |
| `class:active={expr}` | Agrega o quita una clase. |
| `style:width={expr}` | Una propiedad de estilo. |
| `on:click={...}` | Un evento (§3.2). Modificadores: `.prevent`, `.stop`, `.once`. |
| `bind:value={Miembro}` | Enlace en las dos direcciones con algo que se puede asignar. Funciona en `input`, `textarea` y `select`; `bind:checked` para casillas. El pack compila la lectura y la asignación. |
| `ref={Campo}` | Guarda el `Element` en un campo. |

### 3.4 Bloques de estructura

La estructura es de Larva; las condiciones y las colecciones son expresiones del lenguaje:

```html
@if {Items.Count == 0} {
  <p>No hay tareas.</p>
} else if {IsLoading} {
  <p>Cargando…</p>
} else {
  <ul>
    @each item in {Items} key={item.Id} {
      <li class:done={item.Done} on:click={Toggle(item)}>{item.Text}</li>
    }
  </ul>
}
```

- **`@if {expr} { } else if {expr} { } else { }`.** La condición también puede ir entre paréntesis: `@if (Count >= 10) { ... }`.
- **`@each nombre in {colección} key={expr} { }`.**
  - `nombre` queda en alcance de las expresiones de adentro: Larva se lo pasa al pack como un parámetro de esas expresiones (§6.2).
  - `key` mantiene la identidad de cada elemento, aunque cambie de lugar. Sin `key`, cuenta la posición.
  - `@each item, i in {...}` da también el índice.
- **`@switch {expr} { case {A} { } default { } }`.**

## 4. Componentes como etiquetas

Una etiqueta que empieza con mayúscula (`<Counter>`, `<Widgets.Chart>`) es un componente. Se busca por nombre:
1. en el namespace de la vista;
2. en los `@using Nombre.De.Namespace` del archivo;
3. por nombre completo.

```html
<TaskItem Task={item} on:removed={Remove(item)} />
<Card Title="Resumen">
  <p>Contenido para la tarjeta.</p>
</Card>
```

- **Los atributos van a propiedades públicas que se pueden escribir.** Un atributo sin propiedad es un error. Cuando cambia el valor, se escribe la propiedad y el hijo se actualiza.
- **`on:nombre` escucha un `Emitter` del hijo** (`public Emitter<T> Removed;` y `Removed.Emit(x)`). Se llama `Emitter` para no confundirlo con el `Event` del DOM.
- **El contenido entre las etiquetas llega como `Content`.** El hijo lo pone donde escribe `<slot/>`. Con `<slot name="footer"/>` y `<template slot="footer">`, hay varios.

## 5. Qué hace una etiqueta según cómo está hecha la clase

La etiqueta `<A>` siempre crea una instancia de la clase `A`. Lo que dibuja y cómo se comporta depende de cómo se escribió `A`:

| Cómo está hecha `A` | Qué pasa |
| --- | --- |
| **1. Solo un `A.weave`** | El `.weave` es la clase entera: su HTML, sus expresiones y su `@code`. |
| **2. `A.weave` y una clase `A` en código** (`A.ant`, u otro lenguaje), que hereda de `Component` | Las dos partes son **la misma clase** (como una clase parcial). Larva agrega a la clase `A` del código los miembros que genera la vista: el DOM, los enlaces y los manejadores. Las expresiones de la vista ven todos los miembros de `A`, también los privados. **La vista y el código pueden estar en lenguajes distintos.** |
| **3. Solo una clase `A` en código** que hereda de `Component` y sobrescribe `Render(Builder b)` | Un componente sin marcado, que arma su DOM a mano (`b.Open("div")`, `b.Text(...)`, `b.Close()`). Sirve para componentes muy dinámicos o generados. |
| **4. Una clase `A` con `[Element("mi-contador")]`** (en cualquiera de las formas anteriores) | Además de usarse como `<A>`, se registra como **elemento HTML propio** (`customElements.define`). Una página escrita a mano, o una app de JavaScript, la usa como `<mi-contador title="x">`: los atributos van a sus propiedades y sus `Emitter` se convierten en eventos del DOM. Así una app de Larva se mete de a poco en un sitio existente. |
| **5. Una clase `A` que no es un componente** | Error al compilar: `WV0201: <A> needs a component: A does not derive from System.Web.Components.Component`. |

En la forma 2, la parte que hace falta en HIR es **juntar miembros en un tipo que ya existe**. HIR no tiene clases parciales: lo hace el compilador de vistas sobre el `TypeDef` de `A`, en el mismo assembly, antes del enlace. Para evitar sorpresas, la clase de código tiene que heredar de `Component`. Si la vista y la clase declaran un mismo miembro, es un error (`WV0210`).

## 6. Los language packs

### 6.1 Lo que declara un pack

El manifiesto (`language.json`) agrega:

```json
"views": {
  "quotes": ["\"", "'"],
  "escape": "\\",
  "lineComment": "//",
  "blockComment": ["/*", "*/"]
}
```

Si un pack no declara `views`, no se puede usar en `@language`. Igual sirve para escribir clases de código (formas 2 y 3) que otras vistas usan.

### 6.2 La consulta `view`

Larva y los packs hablan con consultas JSON (`info`, `compile`, `catalog`, `source`). Se agrega `view`. Larva le pasa al pack:

```json
{
  "class": "App.Counter",
  "base": "System.Web.Components.Component",
  "merge": false,
  "prelude": [{ "text": "...", "span": [3, 1] }],
  "members": [{ "text": "public: str Title ...", "span": [12, 1] }],
  "fragments": [
    { "id": 0, "kind": "expression", "text": "Count > 10", "span": [5, 22], "locals": [] },
    { "id": 1, "kind": "handler", "text": "Count++", "span": [6, 25], "locals": [{ "name": "e", "type": "System.Web.Event" }] },
    { "id": 2, "kind": "expression", "text": "item.Text", "span": [9, 60], "locals": [{ "name": "item", "from": 3 }] },
    { "id": 3, "kind": "collection", "text": "Items", "span": [8, 24], "locals": [] },
    { "id": 4, "kind": "assignable", "text": "Name", "span": [14, 20], "locals": [] }
  ],
  "references": ["<el catálogo del proyecto y de System.Core>"]
}
```

El pack responde con un HIR que tiene la clase (o solo sus miembros nuevos, si `merge` es `true`):
- los miembros de `@code`;
- un método por fragmento:
  - `$e0() : <tipo que el pack infiere>`;
  - `$h1(Event e)`;
  - `$c3() : <colección>` y su tipo de elemento;
  - para un `assignable`, `$g4()` y `$s4(valor)`.

Cada error lleva el span del `.weave`. Un local con `from` toma el tipo de elemento de otro fragmento: el pack resuelve primero la colección.

Así **cada pack decide la semántica de su lenguaje**: tipos, conversiones, operadores, si `Count++` es una sentencia válida. Larva no supone nada. Lo único que le pide al pack es saber compilar una expresión o unas sentencias dentro de una clase, cosa que su compilador ya hace.

### 6.3 El compilador de vistas

```text
fuentes (.ant, .otro…) ─language packs──► HIR del proyecto ──┐
                                                              ├─► ViewCompiler ─► HIR completo ─► HirLinker ─► lowering ─► wasm64
archivos .weave ─ parser de Larva ─► fragmentos ─ consulta view al pack ─┘
```

1. Los packs compilan las fuentes normales: existen las clases de código (formas 2 y 3).
2. **`Larva.Web.Views` (proyecto nuevo)**:
   - **Parser:** lee la estructura de cada `.weave` y separa los fragmentos (§3.2).
   - **Consulta `view`:** le pide al pack de cada vista sus métodos, con el catálogo del proyecto como referencia. Primero van las vistas de las que dependen otras (por las etiquetas); una dependencia circular es un error.
   - **Emisor:** genera en HIR la parte de Larva. Junta los miembros del pack con la clase de código si existe (forma 2).
     - `$Mount(Node parent, Node? before)` crea el DOM una vez y guarda los nodos que cambian.
     - `$Update()`: por cada enlace, llama a `$eN()`, compara con el último valor y toca el nodo solo si cambió.
     - `$Unmount()`.
     - Una tabla de componentes por nombre, para `App.Mount<T>` y los elementos propios.
3. El HIR completo se enlaza y se baja como cualquier otro programa.

## 7. En el navegador

### 7.1 El código del componente (`System.Web.Components`)

| Tipo | Qué es |
| --- | --- |
| `Component` | La base. Se puede sobrescribir `Mounted()`, `Updated()`, `Unmounted()` y `Render(Builder)` (forma 3). `Refresh()` avisa de un cambio que no vino de un evento: un temporizador, una respuesta de red o un hilo. |
| `Emitter`, `Emitter<T>` | Los eventos que un componente le ofrece a su padre. |
| `Builder` | El DOM a mano, para la forma 3. |
| `ElementAttribute` | `[Element("nombre-con-guion")]`, para la forma 4. |
| `App` | `App.Mount<Root>("#app")` y el router (§9). |

Un componente se actualiza:
- después de cada evento de su DOM;
- después de `Refresh()`;
- cuando el padre le cambia una propiedad.

Se actualiza una sola vez por turno, aunque haya varios cambios.

### 7.2 La página que se genera

Con `target: web` en el `BUILD` del proyecto, `larva build` escribe `bin/web/`:

| Archivo | Qué es |
| --- | --- |
| `index.html` | Sale del `index.html` del proyecto si existe, o de uno por defecto con `<div id="app">`. |
| `app.wasm`, `app.js` | El programa y el runtime. |
| `app.css` | Los `@style` de todas las vistas. |
| lo que esté en `public/` | Copiado tal cual. |

`larva serve` sirve `bin/web`, vuelve a compilar cuando cambia un archivo y recarga la página.

### 7.3 El DOM en lotes

`JsValue` cruza a JavaScript en cada operación, y eso es caro para un framework. Las vistas usan los servicios `dom.*`, que trabajan con **números de nodo**:

- **Las escrituras** (crear, texto, atributo, clase, insertar, quitar) van a un búfer de la memoria lineal. `dom.flush` las aplica todas juntas al terminar cada actualización.
- **Los eventos** se registran una vez por tipo en la raíz (delegación). JavaScript le pasa a WebAssembly el número de nodo y el de manejador.

Un clic que cambia tres textos son tres operaciones en memoria y un solo cruce.

## 8. Ejemplo con dos lenguajes

```html
<!-- TaskList.weave: la vista en Antril -->
@language antril
@using App.Model

<h2>{Title} ({Pending} pendientes)</h2>
<ul>
  @each task in {Tasks} key={task.Id} {
    <TaskItem Task={task} on:removed={Remove(task)} />
  }
</ul>
```

`TaskList` también tiene una clase `TaskList` escrita en otro lenguaje (forma 2). Ahí están `Tasks`, `Pending` y `Remove`. `TaskItem` puede estar escrito en un tercer lenguaje. Todos son clases del mismo HIR.

## 9. Lo que viene después del núcleo

- **Router:** `@page`, `App.Router` (`history.pushState`) y `<Link to="/...">`.
- **Async:** `Task` conectado a las promesas de JavaScript (`Http.GetJson<T>`, sobre `fetch`). El componente se actualiza cuando termina.
- **Formularios:** validación declarada en la clase.
- **Prerender:** el HTML inicial se genera al compilar (la vista corre en la VM con un DOM falso).
- **Herramientas:**
  - El language server entiende los `.weave`. Le pide al pack del archivo el autocompletado y los errores dentro de `{...}` y `@code`, y resuelve él la estructura y las etiquetas.
  - Resaltado en VS Code.
  - `larva new Web-App` (§13.3).

## 10. Plan por fases

| Fase | Qué incluye | Terminada cuando |
| --- | --- | --- |
| 1. Núcleo | Parser de `.weave`, la consulta `view` en el pack de Antril, emisor, `Component`, formas 1 y 2, `@if`/`@each` con `key`, eventos, `bind:`, componentes hijos, `Content`. DOM con `JsValue`. | La lista de tareas del incremento 9 escrita como vistas funciona en el navegador. Tests del parser, de cada error y de la ejecución en Node con un DOM mínimo. |
| 2. Proyecto web | `target: web`, `bin/web/`, `@style`, `public/`, `larva new web`, `larva serve`. | `larva new web && larva serve` muestra la app y recarga al guardar. |
| 3. DOM en lotes | Los servicios `dom.*`, el búfer, la delegación. | Una lista de 10.000 filas se actualiza con un cruce por evento; medición contra la fase 1. |
| 4. Formas 3 y 4 | `Render(Builder)`, `[Element]` y los elementos propios. | Un componente usado desde una página HTML escrita a mano. |
| 5. Otro lenguaje | La consulta `view` en un segundo pack; una vista en un lenguaje con su clase en el otro. | El mismo ejemplo pasa los mismos tests con las combinaciones de lenguajes. |
| 6. Router y async | `@page`, `Router`, `Link`, `Task` sobre promesas, `Http`. | Una app de dos páginas que carga datos con `fetch`. |
| 7. Herramientas | Language server, resaltado, prerender. | Errores y autocompletado dentro de un `.weave` en el editor. |

## 11. Preguntas abiertas (con recomendación)

1. **¿Un lenguaje por archivo o por bloque?** Varios lenguajes en un mismo `.weave` complicarían el alcance: una expresión en un lenguaje no ve un local declarado en otro. Mezclar lenguajes ya es posible entre la vista y su clase (forma 2) y entre componentes. **Recomendación: uno por archivo.**
2. **¿Extensión?** `.weave` para todos, con `@language` adentro, o una por lenguaje (`.antview`). **Recomendación: `.weave`.** El lenguaje se ve en la primera línea y las herramientas no necesitan una extensión por pack.
3. **¿Actualizar por comparación o por señales?** **Recomendación: comparación** (todos los enlaces del componente después de cada evento). Funciona con clases normales de cualquier lenguaje. Las señales quedan como optimización si la fase 3 muestra que hacen falta.
4. **¿Un pack sin `views`?** Se puede usar para las clases de código, pero no en `@language`. **Recomendación: así**, y la documentación de packs explica cómo agregar la consulta `view`.

## 12. Fase 1: cómo quedó

La fase 1 está hecha. En tres puntos se aparta de §6 y §7, y los tres simplifican sin cerrar las fases siguientes.

### 12.1 Las vistas van dentro de `compile`, no en una consulta `view` aparte

`larva build` separa los `.weave` de las fuentes y los lee con **`Larva.Views`** (`ViewParser`). Después los manda al pack en la misma consulta `compile`, con un campo `views`:

```json
{
  "path": "C:/app/TodoApp.weave", "text": "<el archivo entero>", "class": "TodoApp", "namespace": "Tareas",
  "base": { "name": "Page", "start": 40 },
  "imports": [{ "name": "Tareas.Modelo", "start": 52 }],
  "prelude": [{ "text": "...", "start": 70 }],
  "code": [{ "text": "...", "start": 90 }],
  "template": "<el árbol de nodos en JSON>",
  "fragments": [
    { "id": 0, "kind": "expression", "text": "Title", "start": 120 },
    { "id": 4, "kind": "items", "text": "Visible()", "start": 300 },
    { "id": 6, "kind": "handler", "event": "dom", "text": "Remove(t)", "start": 410,
      "scopes": [{ "item": "t", "itemStart": 290, "index": "i", "indexStart": 293, "collection": "Visible()", "collectionStart": 300 }] },
    { "id": 9, "kind": "assign", "coerce": "yes", "text": "NewText", "start": 200 },
    { "id": 12, "kind": "create", "tag": "Counter", "text": "Counter", "start": 600 },
    { "id": 13, "kind": "set", "tag": "Counter", "tagStart": 600, "member": "Value", "text": "Value", "start": 608 },
    { "id": 15, "kind": "emitter", "tag": "Counter", "tagStart": 600, "member": "clear", "text": "clear", "start": 630 }
  ]
}
```

Así el pack compila la vista junto con las fuentes, en una sola pasada. La vista ve todas las clases del programa y el programa ve la clase de la vista. No hace falta ordenar vistas ni repetir compilaciones. Un pack que no conoce `views` lo ignora, y su manifiesto no tiene la clave `views`: así lo detectan los tests.

### 12.2 El pack escribe la clase en su propio lenguaje

El pack de Antril (`AntrilViews`) escribe código Antril. Cada fragmento es una rama de un override de `Component`:

| Override | Fragmentos |
| --- | --- |
| `ViewTemplate() : str` | El template, como literal. |
| `ViewEval(i32 id, List<any> locals) : any?` | `expression` |
| `ViewItems(id, locals) : List<any>` | `items` |
| `ViewHandle(id, locals, any? e)` | `handler`: `e` es el `Event` del DOM o el valor de un `Emitter`. |
| `ViewAssign(id, locals, any? value)` | `assign`: `bind:` (con `Component.ViewCoerce`) y `ref`. |
| `ViewCreate(id) : Component`, `ViewSet(id, child, value)`, `ViewEmitter(id, child) : Emitter` | Los componentes hijos. |

Los valores de los `@each` llegan en `locals`: el ítem en `2d` y el índice en `2d + 1`, con `d` la profundidad del bucle. El pack los declara con su tipo verdadero. Como Antril no tiene `var`, el pack usa dos formas de tipo que solo acepta en código escrito para vistas (`SourceText.ViewFrom`): `$element(coleccion)`, el tipo que da un `loop` sobre la colección, y `$type(expr)`, el tipo de una expresión. El binder las resuelve con un ensayo (`Probe`) en el lugar donde están, así que ven los locales de los bucles de afuera. Un local de vista se convierte de forma explícita desde `any`; a un tipo nullable se llega pasando por el tipo de adentro.

**Forma 2 sin `partial`.** Si una fuente declara la clase de la vista en su espacio de nombres, el pack agrega el código de la vista al final de ese mismo archivo, con sus `import`. Después junta las dos declaraciones de la clase en el árbol sintáctico (`AntrilViews.Join`). Los miembros de la vista quedan en la clase de verdad y ven sus miembros privados. Si la clase no tiene base, queda como `Component`. Si no existe clase, la vista es la clase (forma 1).

**Errores.** El pack registra dónde quedó cada pedazo de la vista en el código que escribió. Un error de ese código se informa en el `.weave`, con su línea y columna: `TodoApp.weave(20,51): error AN2039: `Task` has no member `Texto``. Los errores de estructura los informa Larva, con códigos `WV`:

| Código | Qué falta |
| --- | --- |
| WV0001 | Un `{` sin cerrar, contando corchetes, cadenas y comentarios del lenguaje. |
| WV0002 | Unas llaves que se esperaban (`@if {...} { ... }`). |
| WV0003 | Una etiqueta sin cerrar, o cerrada con otro nombre. |
| WV0004 | Un bloque sin `}`. |
| WV0005 | Una `}` que no cierra nada (en el texto se escribe `}}`). |
| WV0006 | La forma de `@each`. |
| WV0007 | `@switch`, que todavía no existe. |
| WV0008 | Un `@using`, `@namespace`… sin nombre. |
| WV0009 | Un atributo mal escrito: prefijo, modificador o valor. |
| WV0010 | Un nombre de archivo que no sirve como nombre de clase. |
| WV0011 | Lo que no va en un componente: `class:`, `bind:`, `ref`, texto con `{...}`. |
| WV0012 | Una `@palabra` al principio de una línea que no es una directiva de Weave ni del lenguaje, o una directiva dentro de un elemento. |
| WV0013 | Un comentario, un `<!DOCTYPE>` o un `<?...?>` sin terminar. |

Las advertencias sobre el HTML (`WV0101` a `WV0107`) están en §3.1.1.

### 12.3 El template se interpreta; no se genera HIR por vista

Larva no emite HIR por cada vista. Escribe el árbol de nodos como JSON (`template`), y `System.Web.Components` (Library/System.Core/Components.ant) lo dibuja con `JsValue`:

- Cada nodo con código es un `Binding`: texto, `@html`, atributo, `class:`, `style:`, `bind:`, `@if`, `@each` o componente hijo.
- Después de cada evento, `App.Refresh()` vuelve a evaluar todos los bindings de la página. Solo toca el DOM donde el texto del valor cambió.
- `@each` conserva los nodos de cada clave aunque los ítems cambien de lugar, y los mueve.
- Un componente hijo recibe sus propiedades en cada vuelta. Las de objeto se asignan siempre, porque su texto no dice si cambiaron por dentro.
- Lo que hay entre las etiquetas de un componente (`Content`) se dibuja en su `<slot/>`, evaluado en el padre.

El template se lee una vez por clase. El costo por evento es una evaluación por binding, que es lo que la fase 3 va a medir contra el DOM en lotes.

### 12.4 Lo que quedó para después y lo que se encontró

- `on:clear` en un componente escucha el miembro `Clear`: el pack de Antril pone la primera letra en mayúscula. Las propiedades se escriben tal como están en la clase (`Value={...}`).
- Por ahora la vista y el programa están en el mismo lenguaje: `@language` tiene que coincidir con el de las fuentes. Unir una vista con una clase de otro lenguaje es la fase 5.
- `@page` se acepta y se ignora (fase 6). `@style` se dibuja como un `<style>` dentro del componente (la fase 2 lo junta en `app.css`).
- **Un error de Larva.** En `System.Core`, `valor is str` sin variable, sobre un `any?`, rompe el chequeo de tipos de la IR (`T0 is not in scope`). Con variable (`valor is str s`) funciona. `Components.ant` usa siempre la forma con variable.
- Tests:
  - `tests/Larva.Views.Tests`: el parser y cada error.
  - `WebComponentsTests` (Cli), en Node con un DOM mínimo:
    - el runtime con componentes escritos a mano;
    - la lista de tareas como vistas;
    - los errores en su lugar.
    - Las pruebas de vistas corren si el pack de Antril tiene `views`; `LARVA_TEST_PACK` elige el pack.
  - `ViewTests` (Antril): las formas 1 y 2, los errores y `$type` fuera de las vistas.

## 13. Directivas del lenguaje y render en el servidor

### 13.1 Las directivas las da el lenguaje

Larva no tiene una lista fija de directivas del lenguaje. El pack las dice en su respuesta a `info`, junto con sus comillas y comentarios:

```json
"views": {
  "quotes": ["\"", "'"], "escape": "\\", "lineComment": "//", "blockComment": ["/*", "*/"],
  "directives": [
    { "name": "import", "help": "Names from a namespace...", "example": "@import System.Text" },
    { "name": "attribute", "help": "An attribute on the component's class...", "example": "@attribute [Tag(\"x\")]" }
  ]
}
```

- Lo que diga `info` va por encima del `views` del manifiesto. El manifiesto sigue diciendo si el pack escribe vistas.
- El parser de Weave (`ViewParser`) toma de ahí qué `@palabra` es una directiva. Le pasa al pack cada una, con su texto tal como está escrito (el resto de la línea, o código entre llaves) y dónde empieza: `"directives": [{ "name", "text", "start" }]` en la consulta `compile`.
- El pack de Antril saca el nombre de `@import` de la palabra clave de su lexer. Escribe el texto de cada directiva con su propia sintaxis: `import <texto>;`, el atributo antes de la clase, `<T>` después del nombre, la interfaz después de la base. Si Antril cambia cómo importa o cómo escribe atributos, la vista lo sigue sin tocar Larva. Los errores del texto salen en la línea y la columna del `.weave`.
- Un pack que no da `directives` conserva `@using` e `@inherits`, que Larva le pasa como antes (`imports`, `base`).
- **El editor:**
  - El language server completa y explica las directivas después de una `@` al principio de una línea. Las saca de la misma lista.
  - La gramática de VS Code colorea cualquier `@palabra` al principio de una línea como directiva, y su texto con la gramática del lenguaje.
- No hay `@inject`, porque todavía no hay un modelo de servicios: es un `WV0012` que lista las directivas que hay.

### 13.2 Tres formas de dibujar un componente

El renderer de `System.Web.Components` ya no usa el DOM del navegador directamente. Dibuja sobre nodos (`DomNode`): `BrowserNode` es el DOM del navegador, y `MemoryNode` es un nodo en memoria. Con el mismo código hay tres formas:

| Forma | Dónde corre | Qué hace |
| --- | --- | --- |
| `App.Mount(root, "#app")` | Navegador (wasm) | Dibuja el componente. Si había HTML del servidor, lo reemplaza. |
| `App.Render(root) : str` | Cualquier build (nativo) | Dibuja una vez en memoria y devuelve el HTML (prerender). No llama a `Mounted`. |
| `App.RenderPage(root) : str` | Cualquier build (nativo) | Una página entera para mandar a un navegador y nada más: empieza con `<!DOCTYPE html>` y no lleva marcas, así que no se puede hidratar. |
| `App.RenderPart(root) : str` | Cualquier build (nativo) | Lo mismo sin `<!DOCTYPE html>`: una parte de una página. |
| `App.Hydrate(root, "#app") : bool` | Navegador (wasm) | Toma el HTML que escribió `App.Render`: conserva sus nodos y conecta los eventos, sin redibujar. Si el HTML no es lo que dibuja la vista, redibuja como `Mount` y devuelve `false`. |
| `new Server(() => new Root()).Listen(puerto)` | Nativo, con TCP | Interactivo en el servidor: el componente vive en el servidor. El navegador muestra la página, le manda cada evento y aplica los cambios que le devuelve. |

**El HTML del servidor.** Las anclas de `@if`, `@each`, los componentes y los slots se escriben como `<!---->`. Entre dos textos seguidos va `<!--,-->`, porque el HTML los juntaría en uno. Los textos vacíos no se escriben.

**Hidratar.** El navegador toma los nodos en el orden del documento. Lo que dibuja un `@if`, un `@each`, un componente o un slot va antes de su ancla, así que mientras hidrata los dibuja antes de tomar el ancla. Cada elemento lleva un cursor de cuál de sus hijos sigue. Un texto vacío que falta se crea, y los separadores se quitan. Los valores se escriben después de tomar toda la página, y recién entonces se llama a `Mounted`. Si los valores del cliente son otros (otro estado), los bindings los corrigen como después de un evento.

**Interactivo en el servidor (`Server`).**
- `GET /` abre una página nueva:
  - el servidor crea sus componentes con `make()` y los dibuja en memoria;
  - responde el HTML (la primera pintura) y un script con la página dibujada como lista de cambios.
- Cada evento que escucha la página es un `POST /_weave/event`: `{s, id, type, value, checked, key}`.
  - El servidor pone el `value` y el `checked` en el nodo (lo que lee `bind:`) y corre los handlers.
  - Responde los cambios: `["new", id, tipo, texto]`, `["insert", padre, id, antes]`, `["text", id, v]`, `["attr", id, n, v]`, `["class", id, n, sí]`, `["listen", id, tipo, prevent, stop, once]`, etc.
- Cada página tiene sus componentes y su lista de raíces (`App.Use`). El servidor atiende un pedido a la vez (un `Lock`) y cada conexión en su hilo.
- Una página que el servidor ya olvidó (guarda `Keep`, 1000 por defecto) recibe `[["reload"]]`.
- `Answer(method, path, body)` sirve para que un host con su propio servidor HTTP lo use en sus rutas.

### 13.3 La plantilla `Web-App`

`larva new Web-App Tienda --lang antril` crea:

| Archivo | Qué es |
|---|---|
| `Program.ant` | `Main` sirve la página en vivo (`new Server(() => new Page()).Listen(5000)`). `Browser.Start` la monta en el navegador. |
| `Page.weave` | La página, con `@namespace Tienda`. |
| `wwwroot/index.html` | La página que carga `app.js`. |
| `project.queen` | El proyecto. Incluye los `.weave`. |

- **`larva run`** compila el programa nativo y lo sirve en `http://localhost:5000/`.
- **`larva build --target wasm-llvm --entry Tienda.Browser.Start -o wwwroot/app.js`** compila para el navegador. `wwwroot/` se sirve con cualquier servidor web.

Para esto, una plantilla con código puede traer, además del código:
- **Vistas** (`src/*.weave`). Se compilan con el código, porque el código usa sus clases. Llegan al proyecto como están, con el `@namespace` del proyecto. Sus clases no se escriben como código.
- **Archivos** (`files/`). Se copian con `{{Name}}` y `{{name}}` reemplazados, como en una plantilla de archivos.
- **`next`** en `template.json`. Son las líneas que `larva new` muestra al terminar, con los nombres reemplazados.

`larva new --pack` lleva las vistas y los archivos junto al `template.lva`.

### 13.4 Lo que falta

- **Cambios que no vienen de un evento.** En el modo servidor, un `Refresh()` desde un temporizador no le llega al navegador hasta el próximo evento. Hace falta un canal de vuelta (SSE o WebSocket).
- **El estado del prerender.** El cliente que hidrata crea sus componentes con su propio estado. Si el servidor dibujó con otros datos, el cliente los corrige (no se rompe, pero se ve el cambio). Falta pasar el estado del servidor al cliente.
- **`@typeparam` en una etiqueta.** Un componente genérico se declara, pero `<Box>` todavía no puede dar su tipo (`<Box T="i32">`).
- **HTML que el navegador reordena** (una `<table>` sin `<tbody>`, un `<p>` dentro de otro). No se hidrata: se redibuja.
