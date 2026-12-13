-- Adjustable Lua layout for chart-editor source, template, difficulty, and chart selection.
-- Edit PAGE_DEFAULTS and the row styles below to customize this screen. If this
-- script fails to load or render, Game1 falls back to its built-in C# menus.

local UI = import("uiStyle")

local PAGE_DEFAULTS = {
    source = {
        title = "Chart Editor",
        hint = "Choose what to open or create  |  Up/Down + Enter  |  Esc to go back",
        -- Source rows contain a title and description, so their height is
        -- calculated from the text and padding below instead of using a tall
        -- fixed button height.
        row_height = 0,
    },
    template = {
        title = "Choose Bundle Template",
        hint = "Choose the target bundle layout  |  Up/Down + Enter  |  Esc to go back",
    },
    difficulty = {
        title = "Choose Chart Difficulty",
        hint = "Choose the difficulty to edit first  |  Up/Down + Enter  |  Esc to go back",
        row_height = 72,
    },
    chart_picker = {
        title = "Select Chart",
        hint = "Click to select, click again or press Enter to open  |  Esc to cancel",
        row_height = UI.spacing.row_height_compact,
    },
}

function init()
end

function update(dt)
    _ = dt
end

local function clamp(value, low, high)
    if value < low then return low end
    if value > high then return high end
    return value
end

local function forEachLiteralLine(text, callback)
    local source = tostring(text or "")
    local start_index = 1
    while true do
        local newline = string.find(source, "\n", start_index, true)
        if newline == nil then
            callback(string.sub(source, start_index))
            break
        end
        callback(string.sub(source, start_index, newline - 1))
        start_index = newline + 1
    end
end

local function forEachWord(source_line, callback)
    local index = 1
    while index <= #source_line do
        if string.byte(source_line, index) <= 32 then
            index = index + 1
        else
            local start_index = index
            while index <= #source_line and string.byte(source_line, index) > 32 do
                index = index + 1
            end
            callback(string.sub(source_line, start_index, index - 1))
        end
    end
end

local function wrap_description(text, max_width)
    local result = {}
    local function measured(value)
        return draw.measure_text and draw.measure_text(value, {
            font = UI.fonts.regular,
            size = UI.sizes.description,
        }) or (#value * UI.sizes.description * 0.55)
    end

    forEachLiteralLine(text, function(source_line)
        local line = ""
        local function append_word(word)
            local candidate = line == "" and word or (line .. " " .. word)
            if measured(candidate) <= max_width then
                line = candidate
                return
            end

            if line ~= "" then
                table.insert(result, line)
                line = ""
            end

            -- Also wrap long unbroken paths/tokens instead of leaving them clipped.
            local chunk = ""
            local index = 1
            while index <= #word do
                local first = string.byte(word, index)
                local length = first < 128 and 1 or first < 224 and 2 or first < 240 and 3 or 4
                local glyph = string.sub(word, index, math.min(#word, index + length - 1))
                if chunk ~= "" and measured(chunk .. glyph) > max_width then
                    table.insert(result, chunk)
                    chunk = glyph
                else
                    chunk = chunk .. glyph
                end
                index = index + length
            end
            line = chunk
        end
        forEachWord(source_line, append_word)
        table.insert(result, line)
    end)
    return table.concat(result, "\n")
end

local function draw_new_chart_page(width, height)
    local page_padding = math.min(UI.spacing.page_padding, math.max(24, width * 0.06))
    local content_width = math.max(1, math.min(UI.spacing.content_max_width, width - page_padding * 2))
    local content_height = math.max(1, height - 64)
    local content_x = (width - content_width) * 0.5

    UI.layout_box({ id = "editor_viewport", width = width, height = height })
    UI.layout_box({
        id = "editor_content", parent = "editor_viewport",
        x = content_x, y = 32, width = content_width, height = content_height,
        anchor = "top-left",
    })

    local header_height = math.min(128, math.max(96, content_height * 0.15))
    local title_x, title_y = UI.point("editor_content", "center", "top", 0, 24)
    draw.text(menu.title or "Create New Chart", {
        parent = "editor_content", x = title_x, y = title_y,
        size = UI.sizes.title, color = UI.colors.text,
        font = UI.fonts.bold, anchor = "center", layer = 0,
    })
    local hint_x, hint_y = UI.point("editor_content", "center", "top", 0, 64)
    draw.text(menu.hint or "Select a pack, or leave it unselected to use the root songs folder.", {
        parent = "editor_content", x = hint_x, y = hint_y,
        size = UI.sizes.small, color = UI.colors.muted,
        font = UI.fonts.regular, anchor = "center", layer = 0,
    })
    local destination = tostring(menu.new_chart_destination or "")
    local destination_lines = wrap_description("Chart will be saved to " .. destination, content_width - 8)
    local path_lines = {}
    forEachLiteralLine(destination_lines, function(line) table.insert(path_lines, line) end)
    local path_line_count = #path_lines
    local footer_height = math.min(content_height * 0.58, math.max(178, 144 + path_line_count * 18))
    local footer_y = content_height - footer_height
    local list_top = header_height + 6
    local list_bottom = footer_y - 12
    local list_height = math.max(1, list_bottom - list_top)
    local create_height = 44
    local rows_height = math.max(1, list_height - create_height - 10)
    local row_height = 58
    local row_gap = 7
    local items = menu.items or {}
    local item_count = #items
    local total_rows_height = math.max(0, item_count * (row_height + row_gap) - row_gap)
    local maximum_scroll = math.max(0, total_rows_height - rows_height)
    local scroll_id = "ui_scroll_new_chart_pack_scrollbar"
    local scroll_offset = maximum_scroll > 0 and (tonumber(ui.scroll_position(scroll_id)) or 0) or 0
    scroll_offset = clamp(scroll_offset, 0, maximum_scroll)
    local scrollbar_width = maximum_scroll > 0 and 12 or 0
    local row_width = math.max(1, content_width - scrollbar_width - (maximum_scroll > 0 and 12 or 0))
    local clip = {
        left = content_x, top = 32 + list_top,
        right = content_x + row_width, bottom = 32 + list_top + rows_height,
    }

    if item_count == 0 then
        local empty_x, empty_y = UI.point("editor_content", "center", "top", 0, list_top + rows_height * 0.5)
        draw.text("No packs yet. Create a pack to organize your charts.", {
            parent = "editor_content", x = empty_x, y = empty_y,
            size = UI.sizes.body, color = UI.colors.muted,
            font = UI.fonts.regular, anchor = "center", layer = 2,
        })
    else
        for index, item in ipairs(items) do
            local row_y = list_top + (index - 1) * (row_height + row_gap) - scroll_offset
            if row_y + row_height > list_top and row_y < list_top + rows_height then
                local selected = tonumber(menu.new_chart_selected_pack or -1) == (tonumber(item.index) or (index - 1))
                UI.draw_row({
                    id = "new_chart_pack_" .. tostring(index), parent = "editor_content",
                    x = 0, y = row_y, width = row_width, height = row_height,
                    label = item.label or "", description = item.description or "",
                    selected = selected, value = item.index ~= nil and item.index or (index - 1),
                    action = "select_editor_pack", text_size = UI.sizes.button,
                    description_size = UI.sizes.description, description_gap = 27,
                    padding_y = 7, clip = clip,
                })
            end
        end
    end

    if maximum_scroll > 0 then
        local track_x = row_width + 4
        local thumb = ui.scrollbar_thumb({
            x = track_x, y = list_top, width = scrollbar_width, height = rows_height,
            position = scroll_offset, maximum = maximum_scroll,
            content_extent = total_rows_height, visible_extent = rows_height,
            minimum_thumb = 26,
        })
        -- The pack rows and slider are positioned relative to editor_content.
        -- Keep the visible track/thumb in that same coordinate space; without
        -- this parent their x coordinate is treated as screen-relative and the
        -- scrollbar appears detached near the middle of the screen.
        draw.rect({ parent = "editor_content", x = track_x, y = list_top,
            width = scrollbar_width, height = rows_height,
            color = UI.colors.button, layer = 1 })
        draw.rect({ parent = "editor_content", x = track_x, y = thumb.y,
            width = scrollbar_width, height = thumb.height,
            color = UI.colors.accent, layer = 2 })
        ui.slider({
            id = scroll_id, parent = "editor_content",
            x = track_x, y = list_top, width = scrollbar_width, height = rows_height,
            min = 0, max = maximum_scroll, step = 0, value = scroll_offset,
            thumb_aware = true, content_extent = total_rows_height,
            visible_extent = rows_height, minimum_thumb = 26, axis = "vertical",
            wheel_viewport = {
                x = 0, y = list_top,
                width = math.min(content_width, row_width + scrollbar_width + 4),
                height = rows_height,
            },
        })
    end

    UI.draw_button({
        id = "new_chart_create_pack", parent = "editor_content",
        x = 0, y = list_top + rows_height + 8,
        width = content_width, height = create_height,
        label = "+  CREATE NEW PACK", action = "create_editor_pack",
        variant = "secondary", text_size = UI.sizes.button, layer = 3,
    })

    local path_label_y = footer_y + 2
    for line_index, line in ipairs(path_lines) do
        draw.text(line, {
            parent = "editor_content", x = 0, y = path_label_y + (line_index - 1) * 18,
            size = UI.sizes.small, color = line_index == 1 and UI.colors.muted or UI.colors.text,
            font = line_index == 1 and UI.fonts.regular or UI.fonts.medium,
            anchor = "top-left", layer = 2,
        })
    end

    local picker_y = path_label_y + path_line_count * 18 + 8
    local picker_height = 46
    UI.draw_button({
        id = "new_chart_pick_destination", parent = "editor_content",
        x = 0, y = picker_y, width = content_width, height = picker_height,
        label = "PICK FROM FILE EXPLORER", action = "pick_new_chart_destination",
        variant = "secondary", text_size = UI.sizes.button, layer = 3,
    })

    local controls_y = picker_y + picker_height + 9
    local gap = 10
    local control_width = (content_width - gap * 2) / 3
    local control_height = 48
    UI.draw_dropdown({
        id = "new_chart_format_dropdown",
        x = content_x, y = 32 + controls_y, width = control_width, height = control_height,
        placement = "up", max_height = 240, row_height = 42, gap = 4,
        popup_width = control_width,
        options = menu.new_chart_format_options or {},
        selected = tonumber(menu.new_chart_format_index or 0) or 0,
        action = "select_new_chart_format",
        trigger = {
            id = "new_chart_format_trigger", x = content_x, y = 32 + controls_y,
            width = control_width, height = control_height,
            label = "FORMAT: " .. tostring(menu.new_chart_format_label or "TSC"),
            text_size = UI.sizes.small,
        },
    })
    UI.draw_dropdown({
        id = "new_chart_difficulty_dropdown",
        x = content_x + control_width + gap, y = 32 + controls_y,
        width = control_width, height = control_height,
        placement = "up", max_height = 280, row_height = 42, gap = 4,
        popup_width = control_width,
        options = menu.new_chart_difficulty_options or {},
        selected = tonumber(menu.new_chart_difficulty_index or 3) or 3,
        action = "select_new_chart_difficulty",
        trigger = {
            id = "new_chart_difficulty_trigger", x = content_x + control_width + gap, y = 32 + controls_y,
            width = control_width, height = control_height,
            label = "DIFFICULTY: " .. tostring(menu.new_chart_difficulty_label or "Expert"),
            text_size = UI.sizes.small,
        },
    })
    UI.draw_button({
        id = "new_chart_confirm", parent = "editor_content",
        x = (control_width + gap) * 2, y = controls_y,
        width = control_width, height = control_height,
        label = "CONTINUE", action = "continue_new_chart",
        variant = "primary", text_size = UI.sizes.button, layer = 4,
    })

    if menu.error ~= nil and menu.error ~= "" then
        draw.text(tostring(menu.error), {
            parent = "editor_content", x = content_width * 0.5, y = content_height - 2,
            size = UI.sizes.small, color = UI.colors.error,
            font = UI.fonts.regular, anchor = "bottom", layer = 10,
        })
    end
end

local function draw_name_entry_modal(width, height, options)
    local panel_width = math.min(560, math.max(1, width - 32))
    local detail_text = options.detail_text and wrap_description(options.detail_text, panel_width - 48) or nil
    local detail_lines = {}
    if detail_text ~= nil then
        forEachLiteralLine(detail_text, function(line) table.insert(detail_lines, line) end)
    end
    local detail_line_count = #detail_lines
    local panel_height = math.min(280 + detail_line_count * 20, math.max(1, height - 32))
    local panel_x = (width - panel_width) * 0.5
    local panel_y = (height - panel_height) * 0.5
    local prefix = options.prefix
    local layer = options.layer or 150
    local field_label_y = 104 + detail_line_count * 18
    local input_y = 132 + detail_line_count * 18
    local error_y = 176 + detail_line_count * 18

    UI.draw_modal_backdrop({
        id = prefix .. "backdrop", width = width, height = height,
        layer = layer, action = options.cancel_action,
    })
    UI.draw_panel({ id = prefix .. "panel", x = panel_x, y = panel_y,
        width = panel_width, height = panel_height, color = UI.colors.panel, alpha = 1, layer = layer + 1 })
    draw.rect({ parent = prefix .. "panel", x = 0, y = 0, width = panel_width, height = 5,
        color = UI.colors.accent, layer = layer + 2 })
    draw.text(options.title, { parent = prefix .. "panel", x = panel_width * 0.5, y = 36,
        size = 20, color = UI.colors.text, font = UI.fonts.bold, anchor = "center", layer = layer + 3 })
    draw.text(options.description, {
        parent = prefix .. "panel", x = 24, y = 72,
        size = UI.sizes.small, color = UI.colors.muted,
        font = UI.fonts.regular, anchor = "top-left", layer = layer + 3,
    })
    for line_index, line in ipairs(detail_lines) do
        draw.text(line, {
            parent = prefix .. "panel", x = 24, y = 94 + (line_index - 1) * 18,
            size = UI.sizes.small,
            color = line_index == 1 and UI.colors.muted or UI.colors.text,
            font = line_index == 1 and UI.fonts.regular or UI.fonts.medium,
            anchor = "top-left", layer = layer + 3,
        })
    end
    draw.text(options.field_label, { parent = prefix .. "panel", x = 24, y = field_label_y,
        size = UI.sizes.small, color = UI.colors.muted,
        font = UI.fonts.medium, anchor = "top-left", layer = layer + 3 })

    UI.draw_text_input({
        id = prefix .. "name_input", parent = prefix .. "panel",
        x = 24, y = input_y, width = panel_width - 48, height = 42,
        label = options.text ~= "" and options.text or options.placeholder,
        text = options.text,
        editing = options.editing,
        caret = options.caret,
        selection_start = options.selection_start,
        selection_end = options.selection_end,
        text_width = options.text_width,
        caret_offset = options.caret_offset,
        selection_offset = options.selection_offset,
        selection_width = options.selection_width,
        action = options.input_action, hit_test_priority = 1000,
        text_size = UI.sizes.body, text_color = UI.colors.text,
        background_color = options.editing and UI.colors.selected or UI.colors.button,
        layer = layer + 3,
    })

    local error_text = tostring(menu.error or "")
    if error_text ~= "" then
        local wrapped = wrap_description(error_text, panel_width - 48)
        draw.text(wrapped, { parent = prefix .. "panel", x = 24, y = error_y,
            size = UI.sizes.small, color = UI.colors.error,
            font = UI.fonts.regular, anchor = "top-left", layer = layer + 3 })
    end
    local gap = 12
    local button_width = (panel_width - 48 - gap) * 0.5
    local button_y = panel_height - 62
    UI.draw_button({ id = prefix .. "cancel", parent = prefix .. "panel",
        x = 24, y = button_y, width = button_width, height = 42,
        label = "CANCEL", action = options.cancel_action,
        variant = "secondary", text_size = UI.sizes.button, layer = layer + 4 })
    UI.draw_button({ id = prefix .. "confirm", parent = prefix .. "panel",
        x = 24 + button_width + gap, y = button_y, width = button_width, height = 42,
        label = options.confirm_label, action = options.confirm_action,
        variant = "primary", text_size = UI.sizes.button, layer = layer + 4 })
end

local function draw_new_pack_modal(width, height)
    local pack_name_text = tostring(menu.new_chart_pack_name_text or "")
    draw_name_entry_modal(width, height, {
        prefix = "new_chart_create_pack_modal_",
        title = "CREATE NEW PACK",
        description = "Enter a name for the pack inside .\\songs.",
        field_label = "PACK NAME",
        text = pack_name_text,
        editing = menu.new_chart_pack_name_editing == true,
        caret = menu.new_chart_pack_name_caret,
        selection_start = menu.new_chart_pack_name_selection_start,
        selection_end = menu.new_chart_pack_name_selection_end,
        text_width = menu.new_chart_pack_name_text_width,
        caret_offset = menu.new_chart_pack_name_caret_offset,
        selection_offset = menu.new_chart_pack_name_selection_offset,
        selection_width = menu.new_chart_pack_name_selection_width,
        placeholder = "Enter a pack name",
        input_action = "edit_new_chart_pack_name",
        cancel_action = "cancel_create_editor_pack",
        confirm_action = "confirm_create_editor_pack",
        confirm_label = "CREATE PACK",
    })
end

local function draw_song_folder_name_modal(width, height)
    local song_folder_name_text = tostring(menu.new_chart_song_folder_name_text or "")
    draw_name_entry_modal(width, height, {
        prefix = "new_chart_song_folder_name_modal_",
        title = "CREATE NEW SONG",
        description = "Enter a name for the song folder.",
        detail_text = "Chart will be saved to " .. tostring(menu.new_chart_destination or ""),
        field_label = "SONG FOLDER NAME",
        text = song_folder_name_text,
        editing = menu.new_chart_song_folder_name_editing == true,
        caret = menu.new_chart_song_folder_name_caret,
        selection_start = menu.new_chart_song_folder_name_selection_start,
        selection_end = menu.new_chart_song_folder_name_selection_end,
        text_width = menu.new_chart_song_folder_name_text_width,
        caret_offset = menu.new_chart_song_folder_name_caret_offset,
        selection_offset = menu.new_chart_song_folder_name_selection_offset,
        selection_width = menu.new_chart_song_folder_name_selection_width,
        placeholder = "Enter a song folder name",
        input_action = "edit_new_chart_song_folder_name",
        cancel_action = "cancel_new_chart_song_folder_name",
        confirm_action = "confirm_new_chart",
        confirm_label = "CREATE CHART",
    })
end

function render()
    local width = screen.width or 1920
    local height = screen.height or 1080

-- The editor-exit prompt is the same shared in-game modal used by Song Select.
    if menu.exit_confirm_open then
        UI.draw_confirmation({
            id = "editor_exit",
            width = width, height = height,
            scale = screen.ref_scale or 1,
            layer = 150,
            style = "editor_exit",
            title = "UNSAVED CHANGES",
            message = menu.exit_confirm_close_application
                and "Close TSC and discard these changes?"
                or "Exit the editor and discard these changes?",
            cancel_label = "CANCEL",
            confirm_label = menu.exit_confirm_close_application and "CLOSE TSC" or "EXIT EDITOR",
            cancel_action = "cancel_editor_exit",
            confirm_action = "confirm_editor_exit",
        })
        return
    end

    if menu.new_chart_unsorted_confirm_open then
        UI.draw_confirmation({
            id = "new_chart_unsorted_confirm",
            width = width, height = height,
            scale = screen.ref_scale or 1,
            layer = 150,
            style = "song_select_confirm",
            -- Match the dimmer used by the pack/song name-entry popups,
            -- regardless of any per-style confirmation overlay override.
            overlay_color = { r = 0, g = 0, b = 0, a = 190 },
            title = menu.new_chart_warning_title or "CONFIRM NEW CHART?",
            message = menu.new_chart_warning_message or "Continue?",
            cancel_label = "CANCEL",
            confirm_label = menu.new_chart_warning_confirm_label or "CREATE CHART",
            cancel_action = "cancel_new_chart_unsorted",
            confirm_action = "confirm_new_chart_unsorted",
        })
        return
    end

    local page = menu.page or "source"
    if page == "new_chart" then
        draw_new_chart_page(width, height)
        if menu.new_chart_song_folder_name_dialog_open then
            draw_song_folder_name_modal(width, height)
        elseif menu.new_chart_create_pack_dialog_open then
            draw_new_pack_modal(width, height)
        end
        return
    end
    local defaults = PAGE_DEFAULTS[page] or PAGE_DEFAULTS.source
    local title = menu.title or defaults.title
    local hint = menu.hint or defaults.hint
    local items = menu.items or {}
    local selected = tonumber(menu.selected or 0) or 0
    local row_height = tonumber(menu.row_height) or defaults.row_height or UI.spacing.choice_button_height or UI.spacing.button_height
    local row_gap = tonumber(menu.row_gap) or UI.spacing.choice_button_gap or UI.spacing.button_gap

    local page_padding = math.min(UI.spacing.page_padding, math.max(24, width * 0.06))
    local content_width = math.max(1, math.min(UI.spacing.content_max_width, width - page_padding * 2))
    local content_height = math.max(1, height - 64)
    local content_x = (width - content_width) * 0.5

    UI.layout_box({ id = "editor_viewport", width = width, height = height })
    UI.layout_box({
        id = "editor_content",
        parent = "editor_viewport",
        x = content_x,
        y = 32,
        width = content_width,
        height = content_height,
        anchor = "top-left",
    })

    local content = ui.get("editor_content")
    local header_height = math.min(260, content.height * 0.26)
    UI.layout_box({
        id = "editor_header",
        parent = "editor_content",
        x = 0, y = 0,
        width = content.width,
        height = header_height,
    })

    local title_x, title_y = UI.point("editor_header", "center", "top", 0, header_height * 0.42)
    draw.text(title, {
        parent = "editor_header",
        x = title_x, y = title_y,
        size = UI.sizes.title,
        color = UI.colors.text,
        font = UI.fonts.bold,
        anchor = "center",
        layer = 0,
    })

    local hint_x, hint_y = UI.point("editor_header", "center", "top", 0, header_height * 0.80)
    draw.text(hint, {
        parent = "editor_header",
        x = hint_x, y = hint_y,
        size = UI.sizes.small,
        color = UI.colors.muted,
        font = UI.fonts.regular,
        anchor = "center",
        layer = 0,
    })

    local list_top = header_height + 12
    local list_bottom_padding = 54
    local list_height = math.max(1, content.height - list_top - list_bottom_padding)
    UI.layout_box({
        id = "editor_list",
        parent = "editor_content",
        x = 0, y = list_top,
        width = content.width,
        height = list_height,
    })
    local list_layout = ui.get("editor_list")

    local available_height = math.max(1, list_layout.height)
    local row_heights = {}
    local row_descriptions = {}
    local description_gap = UI.sizes.button + 6
    local description_line_height = UI.sizes.description * 1.25
    local row_padding_y = 16
    for index, item in ipairs(items) do
        local text_size = page == "chart_picker" and UI.sizes.body or UI.sizes.button
        local minimum_height = math.max(row_height, text_size + row_padding_y * 2)
        if page == "source" and item.description ~= nil and item.description ~= "" then
            -- The source chooser uses content-sized cards. Its previous 118 px
            -- minimum left a large unused area below one-line descriptions,
            -- even though the text-based height was already calculated here.
            minimum_height = text_size + row_padding_y * 2
        end
        if item.description ~= nil and item.description ~= "" then
            local description = wrap_description(item.description, list_layout.width - UI.spacing.row_padding_x * 2)
            row_descriptions[index] = description
            local lines = 1
            for char_index = 1, #description do
                if string.byte(description, char_index) == 10 then lines = lines + 1 end
            end
            local content_height = description_gap + lines * description_line_height
            row_heights[index] = math.max(minimum_height,
                math.ceil(row_padding_y * 2 + content_height))
        else
            row_heights[index] = minimum_height
        end
    end
    local visible_count
    if page ~= "chart_picker" then
        visible_count = #items
    else
        local compact_height = math.max(row_height, UI.sizes.body + row_padding_y * 2)
        visible_count = math.max(0, math.floor((available_height + row_gap) / (compact_height + row_gap)))
        visible_count = math.min(visible_count, #items)
    end
    if visible_count > 0 then
        local first = clamp(
            selected - math.floor((visible_count - 1) * 0.5),
            0,
            math.max(0, #items - visible_count))

        local dynamic_y = 0
        for slot = 1, visible_count do
            local item_index = first + slot
            local item = items[item_index]
            local item_height = row_heights[item_index] or row_height
            local row_x, row_y = 0, dynamic_y
            dynamic_y = dynamic_y + item_height + row_gap
            UI.draw_row({
                id = "menu_item_" .. tostring(item_index),
                parent = "editor_list",
                x = row_x,
                y = row_y,
                width = list_layout.width,
                height = item_height,
                label = item.label or "",
                description = row_descriptions[item_index] or item.description,
                selected = (item_index - 1) == selected,
                value = item.index ~= nil and item.index or (item_index - 1),
                text_size = page == "chart_picker" and UI.sizes.body or UI.sizes.button,
                description_size = UI.sizes.description,
                padding_y = row_padding_y,
                description_gap = description_gap,
            })
        end
    end

    local error = menu.error
    if error ~= nil and error ~= "" then
        local error_x, error_y = UI.point("editor_content", "center", "bottom", 0, -8)
        draw.text(error, {
            parent = "editor_content",
            x = error_x,
            y = error_y,
            size = UI.sizes.small,
            color = UI.colors.error,
            font = UI.fonts.regular,
            anchor = "center",
            layer = 5,
        })
    end
end
