# Skin-owned Lua screens

TSC keeps its real game states in C#, but menu skins can use a Lua screen manager
for additional pages inside a host screen. This is useful for settings sub-pages,
pre-game options, confirmation pages, and custom menu flows. It does not replace
chart loading, settings persistence, gameplay, or the native screen transitions.

## Song Select integration

The Default `songSelect.lua` now creates a screen manager and renders the active
Lua page. A custom skin can add an optional extension at:

```text
Skins/<YourSkin>/scripts/screens/songSelect.lua
```

The filename must be exactly `songSelect.lua` because the host imports
`screens/songSelect` (without the `.lua` suffix). Renaming the downloaded
`TSC-934-pregame-demo.lua` file is therefore required. The extension is loaded
by the Default Song Select host script; if the selected skin supplies its own
`scripts/songSelect.lua`, that script must also include the screen-manager host
integration and extension import.

The extension must return either a function that accepts the manager, or a table
with a `register(manager)` function. The example is provided at
`Skins/Default/examples/screens/songSelect.lua`.

A minimal extension looks like this:

```lua
return function(screens)
    screens:register("pre_game", {
        render = function(context, params, manager)
            -- Use the regular draw.*, ui.*, assets, fonts, and screen APIs here.
        end,
        input = function(action, params, manager)
            if action == "back" then
                manager:back()
                return true
            end
            return true
        end,
    })

    screens:extend("song_select", {
        input = function(action, params, manager)
            if action == "confirm" then
                manager:open("pre_game")
                return true
            end
            return false -- Keep TSC's native behavior for everything else.
        end,
    })
end
```

## Screen manager API

Import the reusable module from any skin Lua script:

```lua
local ScreenManager = import("ui/screenManager")
local screens = ScreenManager.new({ max_depth = 32 })
```

A screen is registered once by name:

```lua
screens:register("details", {
    render = function(context, params, manager) end,
    update = function(dt, params, manager, context) end,
    input = function(action, params, manager, context) return false end,
    on_enter = function(params, manager) end,
    on_suspend = function(params, manager) end,
    on_resume = function(params, manager) end,
    on_leave = function(params, manager) end,
})
```

Available operations:

| Operation | Behavior |
|---|---|
| `register(name, definition)` | Register a new page. Duplicate names are rejected. |
| `extend(name, callbacks)` | Add or replace callbacks on an existing page. |
| `set_root(name, params)` | Clear the stack and set its root page. |
| `open(name, params)` | Push a page above the current page. |
| `replace(name, params)` | Replace the current page. |
| `back()` | Pop the current page; returns `false` at the root. |
| `reset()` | Return to the current root page. |
| `render(context)` | Render the current page. |
| `update(dt, context)` | Update the current page. |
| `input(action, context)` | Send an input action to the current page. |
| `current()` | Return current name, parameters, and definition. |
| `current_name()` | Return the current page name. |
| `current_params()` | Return the current page parameters. |
| `depth()` | Return the number of pages in the stack. |
| `contains(name)` | Check whether a page is anywhere in the stack. |
| `is_registered(name)` | Check whether a page name is registered. |

`input` should return `true` when it consumes an action. If the current page
returns `false` for `back`, the manager automatically pops one page when possible.
At the root, an unconsumed action is returned to TSC so its normal keyboard or
controller behavior remains active. On the Song Select screen, `confirm` can
return `false` from a pre-game page to use TSC's existing chart-start action.
Both keyboard/controller Confirm and the mouse Continue button are routed
through this same input hook, so the pre-game page opens consistently regardless
of input device. The demo logs a message when its extension is successfully loaded.

The manager is reusable, but host integration is currently provided by Song
Select. Other host screens need their own input/render bridge before they can
accept independently registered pages. The existing `screen` global remains the
read-only viewport object; use the local manager variable (often named
`screens`) for page navigation.
