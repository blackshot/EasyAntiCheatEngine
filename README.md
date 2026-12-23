# Anti Cheat Engine (tModLoader)

Detecta cambios en el inventario de los jugadores que no corresponden a ninguna acción real en el mapa (edición de memoria con Cheat Engine), los revierte y los registra en un log del servidor. Además, el cliente busca Cheat Engine en ejecución y, si lo encuentra, cierra el juego.

## Por qué es `side = Both`

En Terraria multijugador el inventario lo controla el **cliente**: él le avisa al servidor "mi slot X ahora tiene Y" y el servidor lo acepta. Por eso:

| Parte | Dónde corre | Por qué |
|---|---|---|
| Detección de inventario | Servidor | El servidor recibe cada cambio de inventario y ve los eventos del mundo (recoger items, cofres...). Un cliente modificado no puede engañarlo. |
| Reversión | Cliente (orden del servidor) | El cliente vanilla **ignora** los cambios que el servidor intenta hacerle a su propio inventario. Una parte pequeña del mod en el cliente aplica la corrección. |
| Escáner de Cheat Engine | Cliente | Solo el cliente puede ver los procesos de su propio PC. |

tModLoader descarga el mod solo a quien entra al servidor.

## Cómo funciona la detección (servidor)

Cada jugador tiene un **libro contable** (`PlayerLedger`) con la cantidad legítima de cada item. Todos los contenedores del jugador (inventario, cursor, armadura, tintes, equipo, alcancía, caja fuerte, forja, bóveda del vacío, basura y loadouts) cuentan como una sola bolsa, así que mover cosas entre ellos no cambia nada. Las monedas se cuentan por valor en cobre, así que cambiar 100 de cobre por 1 de plata da igual.

En cada tick:

- **Las disminuciones** siempre se aceptan. Se guardan como "débitos", porque pueden pagar un crafteo o una compra.
- **Los aumentos** necesitan una justificación:

| Justificación | Cómo la verifica el servidor |
|---|---|
| Recoger un item del suelo | Intercepta el paquete de recogida, compara el item del mundo antes y después, y comprueba la distancia |
| Sacar algo de un cofre / maniquí / perchero | Igual, comparando el contenedor antes y después |
| Devolver un item que acaba de salir | Débito del mismo item dentro de `ReturnWindowTicks` |
| Craftear | Busca una receta del resultado cuyos ingredientes (con grupos tipo "cualquier madera") se hayan consumido, **y** que el jugador esté o haya estado en los últimos `StationHistorySeconds` junto a las estaciones de la receta (el servidor revisa los bloques del mapa con la misma función del juego, `Player.AdjTiles`). La mesa de alquimia tiene un trato especial |
| Comprar a un NPC | Estar hablando con un NPC y haber gastado monedas (o medallas de defensor) |
| Vender a un NPC | Un aumento de monedas respaldado por el valor de venta de los items que salieron |
| Reforjar | Hablar con el Duende Chapucero y cambiar solo el prefijo |
| Pescar | Desaparece un corcho del jugador → se permite una captura de pocas unidades |
| Recompensas de NPC | Pescador (tras entregar el pez de misión), comerciante de tintes (planta extraña), recaudador de impuestos |
| Transformaciones | Cubos (vacío ↔ agua/lava/miel) y modos del Shellphone |

Si un aumento sigue sin explicación después de `GraceTicks`, cuenta como **violación**:

1. Se escribe en el log.
2. **Reversión**: el servidor le pide al cliente que cada slot afectado vuelva a lo que tenía antes (esto también deshace los cambios de tipo o de prefijo). Lo que falte se quita de donde esté.
3. **Bloqueo** durante `LockdownSeconds`: el jugador no puede guardar en cofres, soltar items al mundo, usar quick-stack, marcos ni maniquíes. Así no puede "lavar" el item antes de que llegue la corrección.
4. Si el cliente ignora la corrección (cliente modificado), se reenvía. Después de `KickAfterIgnoredCorrections` intentos se le expulsa. También se le expulsa con `KickAfterViolations` detecciones dentro de `ViolationWindowMinutes`.

## Reporte de inventario (contra la "doble edición")

El juego solo le avisa al servidor de un slot cuando difiere de una copia de comparación que guarda el cliente. Si con Cheat Engine se editan **las dos** direcciones (el item real y esa copia), el juego cree que nada cambió y el servidor nunca se entera. Lo descubrimos al probar en una partida real.

Contramedida: cada 2 s el cliente manda un **hash** (8 bytes) de su inventario real, leído directamente de los slots. El servidor calcula el mismo hash sobre la foto que el libro contable ya toma en cada tick. Si no coinciden, le pide al cliente el reporte completo, actualiza su copia y el libro contable hace el resto (justificar o revertir). El hash empaqueta cada slot en dos palabras de 64 bits y las mezcla con `fmix64` de MurmurHash3: unas pocas operaciones por slot, sin asignar memoria. Con `VerboseLog`, cada diferencia queda registrada como `DESYNC`.

## Consola por archivo

Para servidores sin consola accesible (hostings, servidores en segundo plano): escribe líneas en `<carpeta de tModLoader>/AntiCheatEngine/command.txt`, ya sean comandos `anticheat ...` o cualquier comando normal del servidor (`save`, `exit`, `kick`, `say`...). El servidor las ejecuta en el siguiente segundo, borra el archivo y escribe la respuesta en `command-output.txt`.

**Reinicia siempre con `exit`**, nunca matando el proceso: `exit` guarda el mundo y desconecta a los jugadores de forma normal. Con mods de personajes en el servidor como **SSC**, matar el proceso hace perder todo lo que pasó desde el último guardado periódico, tanto del mundo como de los personajes (nos pasó en las pruebas). Solo puede usarlo quien tenga acceso a los archivos del servidor. Ojo: el servidor dedicado de Terraria no actualiza el mundo mientras no hay jugadores conectados, así que el archivo se procesa cuando entra alguien.

## Escáner de Cheat Engine (cliente)

Solo corre conectado a un servidor, nunca en un jugador. Cada 5 s, en un hilo aparte, busca:

1. DLLs que Cheat Engine inyecta en el juego cuando se adjunta (`vehdebug`, `speedhack-`, `allochook-`, `luaclient-`). Esto lo detecta aunque se haya renombrado el ejecutable.
2. Procesos cuyo nombre contenga `cheatengine`.
3. Ventanas cuyo título contenga `Cheat Engine`.

Si encuentra algo, avisa al servidor (que lo registra y lo expulsa) y cierra el juego. El cliente además manda un "latido" cada 10 s. Si el servidor deja de recibirlo durante `ScannerHeartbeatTimeoutSeconds`, expulsa al jugador, porque significa que alguien desactivó o modificó el escáner.

## Activar / desactivar los escáneres (solo el dueño del servidor)

Hay dos interruptores independientes, `InventoryScannerEnabled` y `CheatEngineScannerEnabled`. Con el de Cheat Engine apagado, nadie es escaneado (tampoco se exige el latido), así que el dueño puede usar Cheat Engine. Con el de inventario apagado, no se revierte ni registra ninguna edición.

- **Host & Play**: el host lo cambia en *Mod Configuration → Anti Cheat Engine*. Si otro jugador intenta cambiar la configuración, el servidor lo rechaza (`AcceptClientChanges`).
- **Servidor dedicado**: comando en la consola del servidor:
  ```
  anticheat                     (muestra el estado)
  anticheat cheatengine off
  anticheat inventory on
  ```
  También se puede editar `ModConfigs/EasyAntiCheatEngine_AntiCheatConfig.json` antes de iniciar el servidor.

El cambio se guarda, se sincroniza al instante con todos los clientes y queda en el log (`CONFIG`).

> Ojo: mientras el escáner de Cheat Engine está apagado, **cualquier** jugador conectado puede usar Cheat Engine. Si vas a editar tu propio inventario con Cheat Engine, apaga también el escáner de inventario o agrega tu nombre a `ExemptPlayerNames`; si no, tus ediciones se van a revertir.

## Autoprueba

En la consola del servidor dedicado: `anticheat selftest`.

Ejecuta escenarios contra un jugador simulado, usando el código real del anti-cheat con las recetas, items y NPC reales del servidor (incluidos los de otros mods):

- edición de stack, de tipo de item y de monedas (deben detectarse y la corrección debe ser la correcta)
- mover items entre inventario, alcancía y basura (no es trampa)
- recoger del suelo (cerca: se acepta / a distancia imposible: se rechaza)
- sacar de un cofre
- fabricar a mano, con estación, sin estación y sin gastar ingredientes
- comprar y vender a un NPC (pagando / sin pagar)
- pescar (con corcho / sin corcho)
- bloqueo de cofres tras una detección
- retiro de Magic Storage a través del enganche real (si está cargado)
- slots de accesorios de mods (si algún mod los agrega)

Todo ocurre dentro de un solo tick con un reloj simulado, en una zona vacía del cielo. Los cambios temporales al mundo (un bloque de mesa de trabajo, un cofre, un NPC, items en el suelo) se deshacen en ese mismo tick. Las detecciones de la prueba no se escriben en el log ni castigan a nadie; solo queda una línea `SELFTEST` con el resumen.

No prueba la parte del cliente (aplicar la corrección, el escáner de Cheat Engine). Eso requiere una partida real.

## Logs

`<carpeta de tModLoader>/AntiCheatEngine/Logs/AAAA-MM-DD.log`, en la máquina del servidor. En Windows: `Documentos\My Games\Terraria\tModLoader\AntiCheatEngine\Logs`.

```
[2026-12-23 18:02:11] [MiMundo] [DETECCION] 'Pepe' (slot 1, 1.2.3.4:7777): aumento injustificado de 998x Platinum Coin...
  Cantidad legítima 1, actual 999. Slots: Inventory[50]. Pos (4200,310). consumos recientes: ... Acción: revertir.
[2026-12-23 18:02:12] [MiMundo] [CORREGIDO] 'Pepe' ...: ... ya no está en su inventario
```

Categorías: `DETECCION`, `CORREGIDO`, `REINTENTO`, `EXPULSION`, `SOSPECHA` (recogidas a distancia imposible), `CHEAT ENGINE`, y con `VerboseLog` también `OK` y `BLOQUEO`.

## Instalación / compilación

1. Copia (o enlaza) esta carpeta a `Documentos\My Games\Terraria\tModLoader\ModSources\EasyAntiCheatEngine`. El nombre de la carpeta tiene que ser exactamente ese.
   Con un enlace puedes seguir editando aquí: `mklink /J "%USERPROFILE%\OneDrive\Documentos\My Games\Terraria\tModLoader\ModSources\EasyAntiCheatEngine" "<esta carpeta>"`
2. En tModLoader: *Workshop → Develop Mods → Build* en `EasyAntiCheatEngine`.
3. Activa el mod en el servidor. La configuración está en *Mod Configuration → Anti Cheat Engine* (o en `ModConfigs/EasyAntiCheatEngine_AntiCheatConfig.json` en el servidor dedicado).

## Ajuste de falsos positivos

- Activa `VerboseLog` un rato y revisa qué justificó cada aumento.
- Los **mods que dan items directo al inventario** (sin soltarlos al mundo) provocan falsos positivos. Opciones:
  - Que el mod (o un parche) declare la entrega desde el servidor: `ModLoader.GetMod("EasyAntiCheatEngine")?.Call("GrantCredit", jugador, tipoItem, cantidad, prefijo, "motivo")`.
  - Agregar esos items a `IgnoredItems`.

## Magic Storage

Integración incluida (`Common/Compat/MagicStorageCompat.cs`), solo se activa si Magic Storage está cargado:

| Acción en Magic Storage | Cómo queda cubierta |
|---|---|
| Sacar items del almacenamiento | Enganche a su `AuditSystem.ReportItemWithdraw` en el servidor (jugador e item exactos) |
| Sacar una estación del Acceso de Crafteo | Enganche a `TECraftingAccess.processClientOperations` en el servidor |
| Craftear usando el almacenamiento | El resultado cae al suelo junto al jugador → crédito por recogida |
| Quitar un núcleo de una unidad | Cae al suelo → crédito por recogida |
| Depositar / sobrantes devueltos | Disminución normal / devolución reciente |

Al iniciar el servidor, el log de tModLoader (`server.log`) debe mostrar líneas `Magic Storage integration: hooked ...`. Si aparece `Magic Storage integration incomplete`, una actualización de Magic Storage cambió esos métodos: los retiros se marcarían como trampa (y el item se perdería), así que hay que actualizar la integración antes de usar esa versión.
- Para los admins que usan herramientas de items: `ExemptPlayerNames`.
- El modo Viaje queda exento por defecto (la duplicación de investigación es del lado cliente).

## Límites conocidos (honestos)

- **El estado inicial no se valida**: el libro se crea con lo que trae el jugador al entrar. Un personaje editado antes de conectarse no se detecta. Para eso hace falta SSC (personajes guardados en el servidor).
- **Los cambios de stack se detectan; otros campos no**: si alguien edita otros campos del item que no sean tipo, prefijo o cantidad, no se ve.
- **El crafteo no comprueba las condiciones especiales** de las recetas (cerca de agua, cementerio, etc.); sí comprueba ingredientes y estaciones. Mods con objetos que funcionan como estación portátil: agrégalos a `CraftingStationExemptItems` (el Acceso de Crafteo portátil de Magic Storage ya está incluido). Las estaciones guardadas en un Acceso de Crafteo cercano cuentan como presentes.
- **Pesca y recompensas de NPC son ventanas permisivas**: durante esa ventana se acepta cualquier item de pocas unidades.
- **Spawn de items por paquete**: un cliente modificado puede crear items en el mundo mandando paquetes, y la regla de recogida los acreditaría. Esto es un hack de red, no una edición de memoria, y queda fuera del alcance. Solo se bloquea durante el lockdown.
- **El escáner de Cheat Engine es fácil de evadir**: busca nombres, títulos y DLLs conocidas, así que lo saltan un Cheat Engine recompilado con otro nombre, otros editores de memoria o un cliente que no ejecute el escáner (en ese caso lo expulsa el latido, salvo que también lo falsifique). Esta es una barrera para el tramposo casual. La defensa real es la del servidor, que no depende del cliente.
- **Contenedores de mods**: los slots de accesorios agregados por mods (`ModAccessorySlot`) sí se cuentan (se leen por reflexión desde tModLoader). Otros contenedores propios de mods que no sincronicen con el servidor no se ven.
- **Magic Storage confía en el cliente al craftear**: el cliente le dice al servidor qué crafteó. Si Magic Storage acepta un crafteo falso, el resultado cae al suelo y el anti-cheat lo da por legítimo. Esto lo tiene que validar Magic Storage.
