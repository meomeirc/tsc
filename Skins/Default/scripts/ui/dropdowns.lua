-- Shared single-select dropdown component.
-- The controller owns open state, placement, clipping, dismissal and scrolling;
-- skins continue to own every visible color, font and shape.
local UI = ui_style
if type(UI) ~= "table" then error("ui_style is not available") end

local open_dropdown_id = nil
local dropdown_was_open = {}
local DEFAULT_LAYER = 120
local DEFAULT_BACKDROP_PRIORITY = 0
local DEFAULT_OPTION_PRIORITY = 10
local BACKGROUND_ALPHA = 0.98

local function number(value, fallback)
    value = tonumber(value)
    if value == nil or value ~= value then return fallback end
    return value
end

local function clamp(value, minimum, maximum)
    return math.max(minimum, math.min(maximum, value))
end

local function safe_id(value)
    return tostring(value or "dropdown"):gsub("[^%w_]", "_")
end

function UI.close_dropdown(id)
    if id == nil or open_dropdown_id == id then
        open_dropdown_id = nil
    end
end

function UI.set_dropdown_open(id, is_open)
    assert(id ~= nil, "UI.set_dropdown_open requires id")
    if is_open == true then
        open_dropdown_id = id
    elseif open_dropdown_id == id then
        open_dropdown_id = nil
    end
    return open_dropdown_id == id
end

function UI.toggle_dropdown(id)
    assert(id ~= nil, "UI.toggle_dropdown requires id")
    return UI.set_dropdown_open(id, open_dropdown_id ~= id)
end

function UI.open_dropdown_id()
    return open_dropdown_id
end

-- Draws an anchored dropdown. x/y/width/height describe the owning control;
-- placement is "up", "down" or "auto". Set open=true to let the host own the
-- open state (as the chart editor does), or omit it to use the shared state.
function UI.draw_dropdown(options)
    options = options or {}
    local id = assert(options.id, "UI.draw_dropdown requires id")
    local options_list = options.options or {}
    local anchor_x = number(options.x, 0)
    local anchor_y = number(options.y, 0)
    local anchor_width = math.max(1, number(options.width, 1))
    local anchor_height = math.max(1, number(options.height, 1))
    local screen_width = math.max(1, number(screen and screen.width, anchor_x + anchor_width))
    local screen_height = math.max(1, number(screen and screen.height, anchor_y + anchor_height))
    local controlled = options.open ~= nil
    local is_open = controlled and options.open == true or (not controlled and open_dropdown_id == id)

    if type(options.trigger) == "table" then
        local trigger = options.trigger
        local trigger_id = trigger.id or (tostring(id) .. "_trigger")
        UI.draw_button({
            id = trigger_id,
            x = number(trigger.x, anchor_x), y = number(trigger.y, anchor_y),
            width = number(trigger.width, anchor_width), height = number(trigger.height, anchor_height),
            label = trigger.label or "",
            selected = is_open or trigger.selected == true,
            variant = trigger.variant,
            background_color = trigger.background_color,
            text_color = trigger.text_color,
            text_size = trigger.text_size,
            font = trigger.font,
            accent = trigger.accent,
            clip = trigger.clip,
            layer = trigger.layer or options.layer or 1,
            hit_test_priority = trigger.hit_test_priority or options.trigger_priority or 130,
            on_click = function()
                local next_open = not is_open
                if controlled then
                    if type(options.on_toggle) == "function" then options.on_toggle(next_open) end
                else
                    UI.set_dropdown_open(id, next_open)
                end
                if trigger.action then ui.dispatch(trigger.action, trigger.value) end
            end,
        })
        is_open = controlled and options.open == true or (not controlled and open_dropdown_id == id)
        anchor_x = number(trigger.x, anchor_x)
        anchor_y = number(trigger.y, anchor_y)
        anchor_width = math.max(1, number(trigger.width, anchor_width))
        anchor_height = math.max(1, number(trigger.height, anchor_height))
    end

    if not is_open then
        dropdown_was_open[id] = nil
        return { open = false }
    end

    -- When a dropdown has a trigger button, its options should inherit the
    -- trigger's typography unless the caller explicitly styles the list.
    -- This keeps Settings selections the same size and weight as their button.
    local trigger_options = type(options.trigger) == "table" and options.trigger or nil
    local dropdown_text_size = number(options.text_size,
        trigger_options and number(trigger_options.text_size, UI.sizes.button) or UI.sizes.button)
    local dropdown_font = options.font or
        (trigger_options and trigger_options.font) or UI.fonts.medium

    local just_opened = dropdown_was_open[id] ~= true
    dropdown_was_open[id] = true

    local row_height = math.max(1, number(options.row_height, 40))
    local padding = math.max(0, number(options.padding, 4))
    local gap = math.max(0, number(options.gap, 4))
    local requested_max_height = math.max(row_height, number(options.max_height, 280))
    local popup_width = math.min(math.max(1, number(options.popup_width, anchor_width)), math.max(1, screen_width - 8))
    local natural_height = #options_list * row_height + padding * 2
    local max_height = math.min(requested_max_height, math.max(1, screen_height - 8))

    local placement = tostring(options.placement or "auto")
    if placement ~= "up" and placement ~= "down" and placement ~= "auto" then
        placement = "auto"
    end
    local above_space = math.max(0, anchor_y - gap)
    local below_space = math.max(0, screen_height - anchor_y - anchor_height - gap)
    if placement == "auto" then
        placement = above_space >= below_space and "up" or "down"
    end
    local available_height = placement == "up" and above_space or below_space
    if available_height < math.min(row_height + padding * 2, natural_height) then
        local alternate_space = placement == "up" and below_space or above_space
        if alternate_space > available_height then
            placement = placement == "up" and "down" or "up"
            available_height = alternate_space
        end
    end

    local popup_height = math.min(math.max(1, natural_height), max_height, math.max(1, available_height))
    local popup_x = clamp(number(options.popup_x, anchor_x), 0, math.max(0, screen_width - popup_width))
    local popup_y = placement == "up"
        and (anchor_y - gap - popup_height)
        or (anchor_y + anchor_height + gap)
    popup_y = clamp(popup_y, 0, math.max(0, screen_height - popup_height))

    local layer = number(options.layer, DEFAULT_LAYER)
    local backdrop_priority = number(options.backdrop_priority, DEFAULT_BACKDROP_PRIORITY)
    local option_priority = number(options.option_priority, DEFAULT_OPTION_PRIORITY)
    local backdrop_id = "ui_dropdown_" .. safe_id(id) .. "_backdrop"
    local viewport_id = "ui_dropdown_" .. safe_id(id) .. "_viewport"
    local scrollbar_id = "ui_dropdown_" .. safe_id(id) .. "_scrollbar"
    local content_x = popup_x + padding
    local content_y = popup_y + padding
    local scrollbar_width = math.max(0, number(options.scrollbar_width, 12))
    local content_width = math.max(1, popup_width - padding * 2)
    local viewport_height = math.max(1, popup_height - padding * 2)
    local content_height = #options_list * row_height
    local maximum_scroll = math.max(0, content_height - viewport_height)
    local use_scrollbar = maximum_scroll > 0 and options.scroll ~= false
    if not use_scrollbar then scrollbar_width = 0 end
    local list_width = math.max(1, content_width - scrollbar_width - (use_scrollbar and 5 or 0))
    local scroll_offset = use_scrollbar and number(ui.scroll_position(scrollbar_id), 0) or 0
    scroll_offset = clamp(scroll_offset, 0, maximum_scroll)
    local selected_index = nil
    for index, item in ipairs(options_list) do
        if item.selected == true or (options.selected ~= nil and item.value == options.selected) then
            selected_index = index
            break
        end
    end
    if use_scrollbar and just_opened and options.keep_selected_visible ~= false and selected_index ~= nil then
        local selected_top = (selected_index - 1) * row_height
        local selected_bottom = selected_top + row_height
        if selected_top < scroll_offset then
            scroll_offset = selected_top
        elseif selected_bottom > scroll_offset + viewport_height then
            scroll_offset = selected_bottom - viewport_height
        end
        scroll_offset = clamp(scroll_offset, 0, maximum_scroll)
    end
    local clip = {
        left = content_x,
        top = content_y,
        right = content_x + list_width,
        bottom = content_y + viewport_height,
    }

    -- The backdrop is intentionally lower priority than menu options. It wins
    -- against ordinary controls so an outside click dismisses instead of leaking
    -- through; callers can lower it beneath an existing modal.
    ui.button({
        id = backdrop_id, x = 0, y = 0, width = screen_width, height = screen_height,
        hit_test_priority = backdrop_priority,
        on_click = function()
            UI.close_dropdown(id)
            if controlled and type(options.on_toggle) == "function" then
                options.on_toggle(false)
            end
            if options.dismiss_action then
                ui.dispatch(options.dismiss_action, options.dismiss_value)
            elseif type(options.on_dismiss) == "function" then
                options.on_dismiss()
            end
        end,
    })

    UI.draw_panel({
        id = "ui_dropdown_" .. safe_id(id) .. "_panel",
        x = popup_x, y = popup_y, width = popup_width, height = popup_height,
        color = options.background_color or UI.colors.panel,
        alpha = number(options.alpha, BACKGROUND_ALPHA),
        layer = layer,
    })

    -- Gaps and padding inside the popup still block pointer clicks.
    ui.button({
        id = viewport_id, x = popup_x, y = popup_y,
        width = popup_width, height = popup_height,
        hit_test_priority = math.min(0, option_priority - 1),
        on_click = function() end,
    })

    for index, item in ipairs(options_list) do
        local row_y = content_y + (index - 1) * row_height - scroll_offset
        if row_y + row_height > content_y and row_y < content_y + viewport_height then
            local item_id = "ui_dropdown_" .. safe_id(id) .. "_option_" .. safe_id(item.id or index)
            local action = item.action or options.action
            local value = item.value
            local item_click = item.on_click
            local on_click = nil
            if item_click ~= nil or type(item.on_select) == "function" or
                type(options.on_select) == "function" or action ~= nil then
                on_click = function()
                    if options.dismiss_on_select ~= false then
                        UI.close_dropdown(id)
                        if controlled and type(options.on_toggle) == "function" then
                            options.on_toggle(false)
                        end
                    end
                    if type(item_click) == "function" then
                        item_click(value, item)
                    elseif type(item.on_select) == "function" then
                        item.on_select(value, item)
                    elseif type(options.on_select) == "function" then
                        options.on_select(value, item)
                    elseif action ~= nil then
                        ui.dispatch(action, value)
                    end
                end
            end

            local row_width = list_width
            local row_height_actual = math.max(1, row_height - number(options.row_gap, 2))
            if item.enabled == false then
                draw.rect({ x = content_x, y = row_y, width = row_width, height = row_height_actual,
                    color = options.disabled_color or UI.colors.button, alpha = 0.55,
                    clip = clip, layer = layer + 2 })
                draw.text(tostring(item.label or item.title or value or ""), {
                    x = content_x + row_width * 0.5, y = row_y + row_height_actual * 0.5,
                    size = number(item.text_size, dropdown_text_size),
                    color = options.disabled_text_color or UI.colors.muted,
                    font = item.font or dropdown_font,
                    anchor = "center", clip = clip, layer = layer + 4,
                })
            else
                UI.draw_button({
                    id = item_id,
                    x = content_x, y = row_y,
                    width = row_width, height = row_height_actual,
                    label = item.label or item.title or tostring(value or ""),
                    action = on_click == nil and action or nil,
                    value = on_click == nil and value or nil,
                    on_click = on_click,
                    selected = item.selected == true or (options.selected ~= nil and item.value == options.selected),
                    variant = item.variant,
                    background_color = item.background_color,
                    text_color = item.text_color,
                    text_size = number(item.text_size, dropdown_text_size),
                    font = item.font or dropdown_font,
                    accent = item.accent,
                    accent_color = item.accent_color,
                    hit_test_priority = option_priority,
                    clip = clip,
                    layer = layer + 2,
                })
            end
        end
    end

    if use_scrollbar then
        local track_x = content_x + list_width + 3
        local track_y = content_y
        local thumb = ui.scrollbar_thumb({
            x = track_x, y = track_y, width = scrollbar_width, height = viewport_height,
            position = scroll_offset, maximum = maximum_scroll,
            content_extent = content_height, visible_extent = viewport_height,
            minimum_thumb = options.minimum_thumb or 28,
        })
        draw.rect({ x = track_x, y = track_y, width = scrollbar_width, height = viewport_height,
            color = options.scroll_track_color or UI.colors.button, layer = layer + 1 })
        draw.rect({ x = track_x, y = thumb.y, width = scrollbar_width, height = thumb.height,
            color = options.scroll_thumb_color or UI.colors.accent, layer = layer + 2 })
        ui.slider({
            id = scrollbar_id, x = track_x, y = track_y,
            width = scrollbar_width, height = viewport_height,
            min = 0, max = maximum_scroll, step = 0, value = scroll_offset,
            thumb_aware = true, content_extent = content_height,
            visible_extent = viewport_height, minimum_thumb = options.minimum_thumb or 28,
            axis = "vertical",
        })
        if just_opened and selected_index ~= nil and options.keep_selected_visible ~= false then
            ui.set_scroll_position(scrollbar_id, scroll_offset)
        end
    end

    return {
        open = true,
        x = popup_x, y = popup_y, width = popup_width, height = popup_height,
        placement = placement,
        scroll_offset = scroll_offset,
        maximum_scroll = maximum_scroll,
        viewport = clip,
    }
end

return true
