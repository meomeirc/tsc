-- The actual chart editor skin. All editor chrome is submitted through the
-- same draw.* and ui.* APIs used by songSelect and gameplayResult. C# owns chart
-- editing and sends this script semantic state/actions; this file owns layout,
-- fonts, colors, hover treatment, and every visible control.

local UI = import("uiStyle")
local Scroll = import("uiScroll")
local C = UI.colors
local F = UI.fonts
local ACTIVE_SCALE = 1

local function fontSize(name)
    return (UI.sizes[name] or UI.sizes.body) * ACTIVE_SCALE
end

local LAYOUT = {
    margin = 16,
    gap = 6,
    panel_gap = 10,
    button_height = 40,
    bottom_height = 66,
    right_dock_width = 390,
    scroll_speed_width = 160,
    timeline_width = 126,
    action_column_width = 200,
    toolbar_rail_width = 152,
    panels_toolbar_width = 200,
    left_toolbar_max_width = 960,
    bottom_action_columns = 7,
    bottom_action_height = 40,
    bottom_action_gap = 6,
    bottom_action_padding = 6,
    left_rail_width = 360,
    panel_padding = 12,
    row_gap = 6,
    text_regular = UI.sizes.body,
    text_medium = UI.sizes.body,
    caption = UI.sizes.small,
    problem_rows = 5,
    -- The preview editor is intentionally much larger than the other modal
    -- panels. Its invisible ui.button hitboxes below are the authoritative
    -- input geometry consumed by C#; other skins can freely place these regions.
    preview_width = 1280,
    preview_height = 820,
    preview_ruler_y = 145,
    preview_ruler_height = 48,
    preview_timeline_y = 198,
    preview_timeline_height = 300,
    preview_input_y = 570,
    preview_side_margin = 76,
}

local function num(value, fallback)
    value = tonumber(value)
    if value == nil then return fallback end
    return value
end

local function clamp(value, low, high)
    return math.max(low, math.min(high, value))
end

local function fittedText(text, width, size)
    text = tostring(text or "")
    local maxChars = math.max(1, math.floor(width / math.max(1, size * 0.56)))
    local characterCount = 0
    for index = 1, #text do
        local byte = string.byte(text, index)
        if byte < 128 or byte >= 192 then characterCount = characterCount + 1 end
    end
    if characterCount <= maxChars then return text end
    if maxChars <= 1 then return "…" end
    local index = 1
    local included = 0
    while index <= #text and included < maxChars - 1 do
        local byte = string.byte(text, index)
        index = index + (byte < 128 and 1 or byte < 224 and 2 or byte < 240 and 3 or 4)
        included = included + 1
    end
    return string.sub(text, 1, index - 1) .. "…"
end

local function fittedMeasuredText(text, width, size, font)
    text = tostring(text or "")
    width = math.max(0, tonumber(width) or 0)
    size = math.max(1, tonumber(size) or 1)
    font = font or F.regular
    local measureOptions = { font = font, size = size }
    if draw.measure_text(text, measureOptions) <= width then return text end

    local ends = {}
    local index = 1
    while index <= #text do
        local byte = string.byte(text, index)
        index = index + (byte < 128 and 1 or byte < 224 and 2 or byte < 240 and 3 or 4)
        ends[#ends + 1] = math.min(#text, index - 1)
    end

    local low, high, best = 0, #ends, ""
    while low <= high do
        local count = math.floor((low + high) * 0.5)
        local prefix = count == 0 and "" or string.sub(text, 1, ends[count])
        local candidate = prefix .. "…"
        if draw.measure_text(candidate, measureOptions) <= width then
            best = candidate
            low = count + 1
        else
            high = count - 1
        end
    end
    return best
end

-- Split on literal separators instead of Lua patterns. MoonSharp can report
-- "pattern too complex" when a long single-line error message is passed to a
-- non-greedy pattern such as (.-)\n.
local function forEachLiteralLine(text, callback)
    local source = tostring(text or "")
    local startIndex = 1
    while true do
        local newline = string.find(source, "\n", startIndex, true)
        if newline == nil then
            callback(string.sub(source, startIndex))
            break
        end
        callback(string.sub(source, startIndex, newline - 1))
        startIndex = newline + 1
    end
end

local function forEachWord(sourceLine, callback)
    local index = 1
    while index <= #sourceLine do
        local byte = string.byte(sourceLine, index)
        if byte <= 32 then
            index = index + 1
        else
            local startIndex = index
            while index <= #sourceLine and string.byte(sourceLine, index) > 32 do
                index = index + 1
            end
            callback(string.sub(sourceLine, startIndex, index - 1))
        end
    end
end

-- Wrap complete descriptions into measured lines instead of shortening them.
-- This mirrors chartEditorMenu.lua so choice buttons can grow to fit their text.
local function wrapMeasuredText(text, maxWidth, size, font)
    local lines = {}
    size = math.max(1, tonumber(size) or 1)
    maxWidth = math.max(1, tonumber(maxWidth) or 1)
    font = font or F.regular
    local measureOptions = { font = font, size = size }
    local function measured(value)
        return draw.measure_text(value, measureOptions)
    end

    forEachLiteralLine(text, function(sourceLine)
        local line = ""
        local function appendWord(word)
            local candidate = line == "" and word or (line .. " " .. word)
            if measured(candidate) <= maxWidth then
                line = candidate
                return
            end

            if line ~= "" then
                table.insert(lines, line)
                line = ""
            end

            -- A single long path, URL, or error token must not escape the menu.
            -- Split it only at UTF-8 code-point boundaries, never by raw byte.
            local chunk = ""
            local index = 1
            while index <= #word do
                local first = string.byte(word, index)
                local length = first < 128 and 1 or first < 224 and 2 or first < 240 and 3 or 4
                local glyph = string.sub(word, index, math.min(#word, index + length - 1))
                if chunk ~= "" and measured(chunk .. glyph) > maxWidth then
                    table.insert(lines, chunk)
                    chunk = glyph
                else
                    chunk = chunk .. glyph
                end
                index = index + length
            end
            line = chunk
        end

        forEachWord(sourceLine, appendWord)
        table.insert(lines, line)
    end)
    if #lines == 0 then lines[1] = "" end
    return lines
end

-- Editable metadata values use wrapped lines too. Keep the original UTF-8 byte
-- ranges beside each line so the caret and selection can follow text onto later
-- lines without changing the underlying string or its keyboard editing indices.
local function wrapEditableText(text, maxWidth, size, font)
    text = tostring(text or "")
    size = math.max(1, tonumber(size) or 1)
    maxWidth = math.max(1, tonumber(maxWidth) or 1)
    font = font or F.regular
    local measureOptions = { font = font, size = size }
    local function measured(value)
        return draw.measure_text(value, measureOptions)
    end
    local function glyphEnd(source, index)
        local first = string.byte(source, index)
        local length = first < 128 and 1 or first < 224 and 2 or first < 240 and 3 or 4
        return math.min(#source + 1, index + length)
    end
    local function isSpaceGlyph(glyph)
        return glyph == " " or glyph == "\t" or glyph == "\r" or glyph == "\v" or glyph == "\f"
    end

    local lines = {}
    local function addLine(startByte, endByte, nextByte)
        table.insert(lines, {
            text = string.sub(text, startByte, endByte - 1),
            start_byte = startByte,
            end_byte = endByte,
            next_byte = nextByte,
        })
    end
    local function wrapParagraph(startByte, endByte)
        if startByte >= endByte then
            addLine(startByte, startByte, startByte)
            return
        end
        local lineStart = startByte
        while lineStart < endByte do
            local cursor = lineStart
            local fitEnd = lineStart
            local whitespaceStart, whitespaceEnd = nil, nil
            local overflow = false
            while cursor < endByte do
                local nextByte = math.min(endByte, glyphEnd(text, cursor))
                local glyph = string.sub(text, cursor, nextByte - 1)
                local candidate = string.sub(text, lineStart, nextByte - 1)
                if measured(candidate) <= maxWidth or fitEnd == lineStart then
                    fitEnd = nextByte
                    if isSpaceGlyph(glyph) then
                        whitespaceStart, whitespaceEnd = cursor, nextByte
                    end
                    cursor = nextByte
                else
                    overflow = true
                    break
                end
            end

            if not overflow then
                addLine(lineStart, endByte, endByte)
                break
            end

            local lineEnd, nextStart
            if whitespaceStart ~= nil and whitespaceStart > lineStart then
                lineEnd = whitespaceStart
                nextStart = whitespaceEnd
                while nextStart < endByte do
                    local nextByte = math.min(endByte, glyphEnd(text, nextStart))
                    local glyph = string.sub(text, nextStart, nextByte - 1)
                    if not isSpaceGlyph(glyph) then break end
                    nextStart = nextByte
                end
            else
                lineEnd = fitEnd
                nextStart = fitEnd
            end
            if lineEnd <= lineStart then
                lineEnd = math.max(fitEnd, glyphEnd(text, lineStart))
                nextStart = lineEnd
            end
            addLine(lineStart, lineEnd, nextStart)
            lineStart = nextStart
        end
    end

    local paragraphStart = 1
    while true do
        local newline = string.find(text, "\n", paragraphStart, true)
        local paragraphEnd = newline or (#text + 1)
        wrapParagraph(paragraphStart, paragraphEnd)
        if newline == nil then break end
        paragraphStart = newline + 1
        if paragraphStart > #text then
            wrapParagraph(paragraphStart, paragraphStart)
            break
        end
    end
    if #lines == 0 then addLine(1, 1, 1) end
    return lines
end

local function panel(id, x, y, width, height, title, layer)
    -- Keep the shield ID stable: its registered bounds are the panel's real
    -- input region, including blank space and areas with no visible controls.
    ui.button({ id = id .. "_shield", x = x, y = y, width = width, height = height,
        action = "editor.block" })
    UI.draw_panel({
        id = id, x = x, y = y, width = width, height = height,
        color = C.panel, layer = layer or 1,
    })
    if title and title ~= "" then
        draw.text(title, {
            parent = id, x = 14, y = 10, size = fontSize("heading"),
            color = C.text, font = F.regular, anchor = "top-left",
            layer = (layer or 1) + 1,
        })
        draw.rect({
            parent = id, x = 12, y = 42, width = math.max(1, width - 24), height = 1,
            color = C.hover, layer = (layer or 1) + 1,
        })
    end
end

local function label(text, x, y, size, color, parent, layer, font, clip)
    draw.text(tostring(text or ""), {
        parent = parent, x = x, y = y, size = size or fontSize("body"),
        color = color or C.text, font = font or F.regular, anchor = "top-left",
        clip = clip, layer = layer or 10,
    })
end

local function button(item, x, y, width, height, options)
    if item == nil then return end
    options = options or {}
    local disabled = item.enabled == false
    local selected = item.selected == true
    local visualSelected = selected
    if options.selected_visual ~= nil then visualSelected = options.selected_visual end
    if disabled then
        draw.rect({
            id = item.id .. "_disabled", x = x, y = y, width = width, height = height,
            color = C.button, alpha = 0.75, clip = options.clip, layer = options.layer or 4,
        })
        local label = tostring(item.label or "")
        local font = F.regular
        local paddingX = math.min(18, math.max(8, width * 0.06))
        local paddingY = math.min(8, math.max(3, height * 0.12))
        local textSize = UI.fit_button_text_size(label, font,
            options.text_size or fontSize("body"), width - paddingX * 2, height - paddingY * 2)
        draw.text(label, {
            x = x + width * 0.5, y = y + height * 0.5,
            size = textSize, color = C.muted,
            font = font, anchor = "center", clip = options.clip, layer = (options.layer or 4) + 1,
        })
        return
    end
    UI.draw_button({
        id = item.id, x = x, y = y, width = width, height = height,
        label = item.label, action = item.action, value = item.value,
        selected = visualSelected,
        variant = options.variant or item.variant or (selected and "primary" or "secondary"),
        hit_test_priority = options.hit_test_priority,
        accent = options.accent ~= false, accent_color = options.accent_color or item.element_color,
        accent_hover_color = options.accent_hover_color,
        background_color = options.background_color,
        accent_width = options.accent_width or 3,
        font = F.medium, text_size = options.text_size or fontSize("body"),
        text_color = options.text_color, clip = options.clip, layer = options.layer or 4,
    })
end

local function shield(id, x, y, width, height, layer)
    ui.button({ id = id, x = x, y = y, width = width, height = height,
        action = "editor.block" })
    draw.rect({ x = x, y = y, width = width, height = height, color = C.panel,
        alpha = 0.97, layer = layer or 1 })
end

local function drawActionRail(items, x, y, width, layer)
    if items == nil or #items == 0 then return end
    local cols = 1
    local gap = 8 * ACTIVE_SCALE
    local buttonH = 40 * ACTIVE_SCALE
    local buttonW = math.max(1, (width - gap) / cols)
    local panelH = math.ceil(#items / cols) * (buttonH + gap) + 12 * ACTIVE_SCALE
    panel("editor_action_rail", x, y, width, panelH, nil, layer)
    for index, item in ipairs(items) do
        local row = math.floor((index - 1) / cols)
        local col = (index - 1) % cols
        button(item, x + col * (buttonW + gap), y + 6 * ACTIVE_SCALE + row * (buttonH + gap), buttonW, buttonH,
            { layer = (layer or 4) + 2, text_size = fontSize("body") })
    end
end

local function drawBankButtons(items, x, y, width, layer)
    for index, item in ipairs(items or {}) do
        local bx = num(item.x, x)
        local by = num(item.y, y)
        local bw = num(item.width, 62 * ACTIVE_SCALE)
        local bh = num(item.height, 32 * ACTIVE_SCALE)
        local variant = item.variant or (item.selected and "primary" or "secondary")
        UI.draw_button({ id = item.id, x = bx, y = by, width = bw, height = bh,
            label = item.label, action = item.action, value = item.value,
            selected = item.selected == true, variant = variant, font = F.medium, text_size = fontSize("body"),
            accent = variant == "secondary", accent_color = item.selected and C.accent or C.accent_dim,
            layer = (layer or 4) + 2 })
        if item.locked == true then
            local badgeSize = math.max(11, 12 * ACTIVE_SCALE)
            local badgeX = bx + bw - badgeSize - 2 * ACTIVE_SCALE
            local badgeY = by + 2 * ACTIVE_SCALE
            draw.rect({ x = badgeX, y = badgeY, width = badgeSize, height = badgeSize,
                color = C.accent, layer = (layer or 4) + 5 })
            draw.text("L", { x = badgeX + badgeSize * 0.5, y = badgeY + badgeSize * 0.5,
                size = 6 * ACTIVE_SCALE, color = C.primary_text, font = F.medium,
                anchor = "center", layer = (layer or 4) + 6 })
        end
    end
end

-- The toolbar renderer is declared before the input helper, so declare it here
-- to ensure its closure captures the local function rather than a nil global.
local drawTextField

local function drawToolbar(state, screenWidth, x, stripY, width, layer)
    local isPanels = state.panels_view == true
    if isPanels then
        local panelsWidth = math.min(width, LAYOUT.panels_toolbar_width * ACTIVE_SCALE,
            screenWidth * 0.28)
        x = x + width - panelsWidth
        width = panelsWidth
    end
    local menuOpen = state.section ~= "none" and state.section ~= "snap" and state.section ~= "metronome"
    local pad = 8 * ACTIVE_SCALE
    local gap = 5 * ACTIVE_SCALE
    local tabH = 34 * ACTIVE_SCALE
    local panelTabH = 32 * ACTIVE_SCALE
    local panelTabGap = 4 * ACTIVE_SCALE
    local stripH = isPanels
        and (16 * ACTIVE_SCALE + panelTabH * 4 + panelTabGap * 3)
        or (pad * 2 + tabH * 5 + gap * 4)
    local tabs = state.tabs or {}

    -- The bottom toolbar spans the window. This category strip sits just above
    -- it; each expanded menu opens beside the category that owns it.
    panel("editor_toolbar", x, stripY, width, stripH, nil, layer)
    if not isPanels then
        for i, item in ipairs(tabs) do
            button(item, x + pad, stripY + pad + (i - 1) * (tabH + gap),
                width - pad * 2, tabH,
                { layer = (layer or 4) + 2, text_size = fontSize("body") })
        end
    else
        local panelTabs = { state.panel_connector, state.panel_duration, state.panel_select, state.panel_replace }
        for index, item in ipairs(panelTabs) do
            button(item, x + pad, stripY + 8 * ACTIVE_SCALE + (index - 1) * (panelTabH + panelTabGap),
                width - pad * 2, panelTabH,
                { layer = (layer or 4) + 2, text_size = fontSize("body") })
        end
    end

    if isPanels and not menuOpen then
        local attrs = state.panel_attributes or {}
        local attrGap = 4 * ACTIVE_SCALE
        local attrH = 32 * ACTIVE_SCALE
        local rows = math.ceil(#attrs / 2)
        local copyButtonH = 30 * ACTIVE_SCALE
        local copyButtonGap = 4 * ACTIVE_SCALE
        local attrPanelH = 48 * ACTIVE_SCALE + rows * (attrH + attrGap) + copyButtonGap + copyButtonH
        local attrY = stripY - gap - attrPanelH
        -- The animations selector, the controls below it, and their child menus
        -- share the same dock width.
        local attrPanelW = width
        local attrX = x + width - attrPanelW
        panel("editor_panel_attributes", attrX, attrY, attrPanelW, attrPanelH, "ANIMATIONS", layer)
        local attrW = (attrPanelW - pad * 2 - attrGap) / 2
        for i, item in ipairs(attrs) do
            local row = math.floor((i - 1) / 2)
            local col = (i - 1) % 2
            UI.draw_button({ id = item.id,
                x = attrX + pad + col * (attrW + attrGap),
                y = attrY + 44 * ACTIVE_SCALE + row * (attrH + attrGap),
                width = attrW, height = attrH, label = item.label,
                action = item.action, value = item.value, selected = item.selected == true,
                variant = "attribute_" .. tostring(item.value), accent = false,
                text_color = "#FFFFFF", font = F.medium, text_size = fontSize("body"),
                layer = (layer or 4) + 2 })
        end
        local copyButton = state.panel_copy_bank_button
        if copyButton ~= nil then
            button(copyButton, attrX + pad,
                attrY + 44 * ACTIVE_SCALE + rows * (attrH + attrGap),
                attrPanelW - pad * 2, copyButtonH,
                { layer = (layer or 4) + 2, text_size = fontSize("small"), variant = "secondary" })
        end
        return
    end

    if not menuOpen then return end
    local children = state.children or {}
        local isPanelsSingleColumn = isPanels
    local stutterMenu = state.section == "stutter"
    local menuPadding = (stutterMenu and 12 or
        (state.section == "bpm" or state.section == "select" or state.section == "duration") and 9 or 8) * ACTIVE_SCALE
    if isPanels and state.section == "duration" then menuPadding = 5 * ACTIVE_SCALE end
    local headerGap = (stutterMenu and 10 or
        (state.section == "bpm" or state.section == "select" or state.section == "duration") and 8 or 6) * ACTIVE_SCALE
    local menuHeaderH = 34 * ACTIVE_SCALE
    local closeButtonSize = 30 * ACTIVE_SCALE
    local menuMargin = LAYOUT.margin * ACTIVE_SCALE
    local desiredMenuWidth = num(state.menu_width, LAYOUT.right_dock_width) * ACTIVE_SCALE
    local availableMenuWidth = math.max(76 * ACTIVE_SCALE,
        (screenWidth - menuMargin * 2 - menuPadding * 2) * 0.46)
    local menuContentWidth = math.min(desiredMenuWidth, availableMenuWidth)
    local menuWidth = isPanels and width or menuContentWidth + menuPadding * 2
    local menuX = x - gap - menuWidth
    local dockBottom = stripY + stripH
    local function menuTopForHeight(menuH)
        local targetY
        if isPanels then
            local row = state.section == "duration" and 2 or 3
            targetY = stripY + 12 * ACTIVE_SCALE + (row - 1) * (panelTabH + panelTabGap)
        else
            local rootIndex = ({ notes = 1, tools = 2, bpm = 3, notegroups = 4, select = 5 })[state.root_section] or 1
            targetY = stripY + pad + (rootIndex - 1) * (tabH + gap)
        end
        return clamp(targetY, menuMargin, math.max(menuMargin, dockBottom - menuH))
    end

    if stutterMenu then
        local rowLabelH = 17 * ACTIVE_SCALE
        local rowLabelGap = 4 * ACTIVE_SCALE
        local childH = 38 * ACTIVE_SCALE
        local rowGap = 5 * ACTIVE_SCALE
        local rowInset = 6 * ACTIVE_SCALE
        local rowH = rowInset + rowLabelH + rowLabelGap + childH
        local captionRows = state.stutter_pattern == true and 6 or 5
        local menuH = #children > 0
            and (menuPadding * 2 + menuHeaderH + headerGap * 2 + rowH * captionRows + rowGap * captionRows + childH)
            or 56 * ACTIVE_SCALE
        local menuY = menuTopForHeight(menuH)
        panel("editor_toolbar_menu", menuX, menuY, menuWidth, menuH,
            state.menu_title, (layer or 4) + 1)
        UI.draw_button({ id = "editor_menu_close", x = menuX + menuWidth - 38 * ACTIVE_SCALE,
            y = menuY + 5 * ACTIVE_SCALE, width = closeButtonSize, height = closeButtonSize,
            label = "X", action = "editor.menu.close", variant = "danger", accent = false,
            font = F.medium, text_size = fontSize("body"), layer = (layer or 4) + 4 })
        if #children == 0 then return end

        local childByValue = {}
        local captionByValue = {}
        for i, item in ipairs(children) do
            local index = tonumber(item.value)
            if index ~= nil then
                childByValue[index] = item
                captionByValue[index] = (state.control_labels or {})[i]
            end
        end
        local childGap = 5 * ACTIVE_SCALE
        local innerX = menuX + menuPadding + rowInset + 2 * ACTIVE_SCALE
        local innerW = menuWidth - menuPadding * 2 - (rowInset + 2 * ACTIVE_SCALE) * 2
        local cellW = (innerW - childGap) / 2
        local firstRowY = menuY + menuPadding + menuHeaderH + headerGap
        local function drawCaptionedChild(index, x, y, w)
            local caption = captionByValue[index]
            local item = childByValue[index]
            if not item then return end
            local isInput = (state.stutter_ramp == true and (index == 3 or index == 4)) or
                (state.stutter_pattern == true and (index == 3 or index == 4 or index == 5)) or
                (state.stutter_ramp ~= true and state.stutter_pattern ~= true and index >= 3 and index <= 6)
            if tostring(item.label or "") == "" and not isInput then return end
            if caption and caption ~= "" then
                label(caption, x + 2 * ACTIVE_SCALE, y + rowInset,
                    fontSize("small"), C.muted, nil, (layer or 4) + 3)
            end
            local variant = string.sub(tostring(item.label or ""), 1, 6) == "CANCEL" and "warning" or nil
            if isInput then
                local focused = state.stutter_input_focused == true and
                    tonumber(state.stutter_input_child) == index
                drawTextField(item.id, item.label, "editor.child", item.value,
                    x, y + rowInset + rowLabelH + rowLabelGap, w, childH, (layer or 4) + 3,
                    focused, true,
                    focused and state.stutter_input_caret_offset or 0,
                    focused and state.stutter_input_selection_offset or 0,
                    focused and state.stutter_input_selection_width or 0,
                    state.stutter_input_text_width, false, false,
                    focused and state.stutter_input_caret_byte_index or nil,
                    focused and state.stutter_input_anchor_byte_index or nil)
            else
                button(item, x, y + rowInset + rowLabelH + rowLabelGap,
                    w, childH, { layer = (layer or 4) + 3, text_size = fontSize("body"), variant = variant })
            end
        end
        local rowValues = { { 0, 1, 0 }, { 3, 4, 2 }, { 5, 6, 3 }, { 7, 8, 4 } }
        for row = 1, 4 do
            local y = firstRowY + rowValues[row][3] * (rowH + rowGap)
            local pair = rowValues[row]
            drawCaptionedChild(pair[1], innerX, y, cellW)
            drawCaptionedChild(pair[2], innerX + cellW + childGap, y, cellW)
        end

        local patterns = state.stutter_patterns or {}
        local patternY = firstRowY + rowH + rowGap
        label("PATTERN", innerX + 2 * ACTIVE_SCALE, patternY + rowInset,
            fontSize("small"), C.muted, nil, (layer or 4) + 3)
        local selectorY = patternY + rowInset + rowLabelH + rowLabelGap
        local selector = state.stutter_pattern_toggle
        if selector then
            button(selector, innerX, selectorY, innerW, childH,
                { layer = (layer or 4) + 4, text_size = fontSize("body") })
        end
        if state.stutter_pattern_dropdown_open == true and #patterns > 0 then
            local optionGap = 3 * ACTIVE_SCALE
            local optionH = 34 * ACTIVE_SCALE
            local dropdownW = math.min(innerW, 210 * ACTIVE_SCALE)
            local dropdownX = innerX + innerW - dropdownW
            local dropdownY = selectorY + childH + optionGap
            local dropdownH = #patterns * optionH + (#patterns - 1) * optionGap
            local panelBottom = menuY + menuH - menuPadding
            if dropdownY + dropdownH > panelBottom then
                dropdownY = math.max(menuY + menuPadding, selectorY - dropdownH - optionGap)
            end
            draw.rect({ x = dropdownX - 3 * ACTIVE_SCALE, y = dropdownY - 3 * ACTIVE_SCALE,
                width = dropdownW + 6 * ACTIVE_SCALE, height = dropdownH + 6 * ACTIVE_SCALE,
                color = C.panel, alpha = 0.98, layer = (layer or 4) + 8 })
            for i, item in ipairs(patterns) do
                button(item, dropdownX, dropdownY + (i - 1) * (optionH + optionGap),
                    dropdownW, optionH, { layer = (layer or 4) + 9, text_size = fontSize("body") })
            end
        end

        if state.stutter_pattern == true then
            local startHighY = firstRowY + 5 * (rowH + rowGap)
            drawCaptionedChild(9, innerX, startHighY, innerW)
        end

        local actionRow = state.stutter_pattern == true and 6 or 5
        local actionY = firstRowY + actionRow * (rowH + rowGap)
        local actionGap = 5 * ACTIVE_SCALE
        local actionW = (innerW - actionGap * 2) / 3
        for i, index in ipairs({ 10, 11, 12 }) do
            local variant = index == 10 and "success" or index == 11 and "danger" or nil
            button(childByValue[index], innerX + (i - 1) * (actionW + actionGap), actionY,
                actionW, childH, { layer = (layer or 4) + 4, text_size = fontSize("body"),
                    variant = variant })
        end
        return
    end

    if state.section == "notegroups" then
        local menuH = 481 * ACTIVE_SCALE
        local menuY = menuTopForHeight(menuH)
        panel("editor_toolbar_menu", menuX, menuY, menuWidth, menuH, state.menu_title or "NOTE GROUPS", (layer or 4) + 1)
        UI.draw_button({ id = "editor_menu_close", x = menuX + menuWidth - 38 * ACTIVE_SCALE,
            y = menuY + 5 * ACTIVE_SCALE, width = closeButtonSize, height = closeButtonSize,
            label = "X", action = "editor.menu.close", variant = "danger", accent = false,
            font = F.medium, text_size = fontSize("body"), layer = (layer or 4) + 4 })

        local innerX = menuX + menuPadding
        local innerW = menuWidth - menuPadding * 2
        local listTop = menuY + menuPadding + menuHeaderH + headerGap
        local rowH = 50 * ACTIVE_SCALE
        local rowGap = 5 * ACTIVE_SCALE
        local scrollbarW = 18 * ACTIVE_SCALE
        local rowW = math.max(1, innerW - scrollbarW)
        local groups = state.note_groups or {}
        local scrollMax = num(state.note_groups_scroll_max, 0)
        local scrollPosition = num(state.note_groups_scroll, 0)
        local rowPitch = rowH + rowGap
        local scrollRemainder = scrollPosition % rowPitch
        local listHeight = 5 * rowH + 4 * rowGap
        local listBottom = listTop + listHeight
        local listClip = { left = innerX, top = listTop, right = innerX + rowW, bottom = listBottom }
        for slot = 1, 6 do
            local item = groups[slot]
            local rowY = listTop + (slot - 1) * rowPitch - scrollRemainder
            local rowBottom = rowY + rowH
            if rowBottom > listTop and rowY < listBottom then
                if item then
                    button(item, innerX, rowY, rowW, rowH, {
                        layer = (layer or 4) + 3, text_size = fontSize("small"),
                        variant = item.primary_active == true and "primary" or "secondary",
                        clip = listClip,
                    })
                    local heading = tostring(item.header or "")
                    local description = tostring(item.description or "")
                    local groupTextColor = item.primary_active == true and C.primary_text or C.text
                    draw.text(fittedMeasuredText(heading, rowW - 14 * ACTIVE_SCALE, fontSize("body"), F.medium), {
                        x = innerX + 10 * ACTIVE_SCALE, y = rowY + 15 * ACTIVE_SCALE,
                        size = fontSize("body"), color = groupTextColor, font = F.medium, anchor = "left",
                        clip = listClip, layer = (layer or 4) + 5 })
                    draw.text(fittedMeasuredText(description, rowW - 14 * ACTIVE_SCALE, fontSize("small"), F.regular), {
                        x = innerX + 10 * ACTIVE_SCALE, y = rowY + 36 * ACTIVE_SCALE,
                        size = fontSize("small"), color = groupTextColor, font = F.regular, anchor = "left",
                        clip = listClip, layer = (layer or 4) + 5 })
                else
                    draw.rect({ x = innerX, y = rowY, width = rowW, height = rowH,
                        color = C.button, alpha = 0.48, clip = listClip, layer = (layer or 4) + 2 })
                    if slot == 1 and #groups == 0 then
                        draw.text("NO GROUPS YET", { x = innerX + rowW * 0.5, y = rowY + rowH * 0.5,
                            size = fontSize("small"), color = C.muted, font = F.regular, anchor = "center",
                            clip = listClip, layer = (layer or 4) + 4 })
                    end
                end
            end
        end

        if scrollMax > 0 then
            local barX = innerX + innerW - 9 * ACTIVE_SCALE
            Scroll.draw_bar({ id = "editor_note_groups_scrollbar", x = barX, y = listTop,
                width = 6 * ACTIVE_SCALE, height = listHeight, position = scrollPosition,
                maximum = scrollMax, content_extent = listHeight + scrollMax,
                visible_extent = listHeight, minimum_thumb = 24 * ACTIVE_SCALE,
                track_color = C.button, thumb_color = C.accent, layer = (layer or 4) + 4 })
        end

        local actions = state.note_group_actions or {}
        local groupChildH = 38 * ACTIVE_SCALE
        local groupChildGap = 5 * ACTIVE_SCALE
        local footerY = menuY + menuH - menuPadding - 3 * groupChildH - 2 * groupChildGap
        local actionGap = 5 * ACTIVE_SCALE
        local topW = (innerW - actionGap * 2) / 3
        for i, key in ipairs({ "create", "edit", "ungroup" }) do
            local item = actions[key]
            if item then
                button(item, innerX + (i - 1) * (topW + actionGap), footerY, topW, groupChildH,
                    { layer = (layer or 4) + 4, text_size = fontSize("small") })
            end
        end
        local bottomY = footerY + groupChildH + groupChildGap
        local bottomW = (innerW - actionGap) / 2
        for i, key in ipairs({ "remove", "delete_all" }) do
            local item = actions[key]
            if item then
                button(item, innerX + (i - 1) * (bottomW + actionGap), bottomY, bottomW, groupChildH,
                    { layer = (layer or 4) + 4, text_size = fontSize("small") })
            end
        end
        local consolidate = actions.consolidate
        if consolidate then
            local consolidateY = bottomY + groupChildH + groupChildGap
            button(consolidate, innerX, consolidateY, innerW, groupChildH,
                { layer = (layer or 4) + 4, text_size = fontSize("small") })
        end
        return
    end

    local cols = state.section == "superflick" and 3 or
        (isPanelsSingleColumn and 1 or 2)
    local rows = math.ceil(#children / cols)
    local childH = 38 * ACTIVE_SCALE
    local childGap = 5 * ACTIVE_SCALE
    local labelH = 17 * ACTIVE_SCALE
    local labelGap = 4 * ACTIVE_SCALE
    local captions = state.control_labels or {}
    local captionRows = {}
    for i, caption in ipairs(captions) do
        if caption ~= nil and caption ~= "" then
            captionRows[math.floor((i - 1) / cols)] = true
        end
    end
    local captionRowCount = 0
    for _ in pairs(captionRows) do captionRowCount = captionRowCount + 1 end
    local menuH = menuPadding * 2 + menuHeaderH + headerGap * 2 + rows * childH +
        captionRowCount * (labelH + labelGap) + math.max(0, rows - 1) * childGap
    local menuY = menuTopForHeight(menuH)
    panel("editor_toolbar_menu", menuX, menuY, menuWidth, menuH, state.menu_title, (layer or 4) + 1)
    UI.draw_button({ id = "editor_menu_close", x = menuX + menuWidth - 38 * ACTIVE_SCALE,
        y = menuY + 5 * ACTIVE_SCALE, width = closeButtonSize, height = closeButtonSize,
        label = "X", action = "editor.menu.close", variant = "danger", accent = false,
        font = F.medium, text_size = fontSize("body"), layer = (layer or 4) + 4 })
    local childPad = isPanelsSingleColumn and 6 * ACTIVE_SCALE or pad
    local childW = (menuWidth - childPad * 2 - (cols - 1) * childGap) / cols
    local childrenY = menuY + menuPadding + menuHeaderH + headerGap
    for i, item in ipairs(children) do
        local row = math.floor((i - 1) / cols)
        local col = (i - 1) % cols
        local bx = menuX + childPad + col * (childW + childGap)
        local spansFinalRow = cols > 1 and (#children % cols ~= 0) and i == #children
        if spansFinalRow then
            bx = menuX + childPad
            childW = menuWidth - childPad * 2
        end
        local by = childrenY
        for previousRow = 0, row - 1 do
            by = by + childH + childGap
            if captionRows[previousRow] then by = by + labelH + labelGap end
        end
        local caption = captions[i]
        if caption ~= nil and caption ~= "" then
            label(caption, bx + 2 * ACTIVE_SCALE, by + 2 * ACTIVE_SCALE,
                fontSize("small"), C.muted, nil, (layer or 4) + 3)
        end
        local fieldY = by + (caption ~= nil and caption ~= "" and labelH + labelGap or 0)
        if (state.section == "bpm" and i == 1) or (state.section == "duration" and i == 1) then
            local isBpm = state.section == "bpm"
            local focused = isBpm and state.bpm_input_focused == true or
                (not isBpm and state.duration_input_focused == true)
            drawTextField(item.id, item.label, "editor.child", item.value,
                bx, fieldY, childW, childH, (layer or 4) + 3,
                focused, true,
                isBpm and state.bpm_input_caret_offset or state.duration_input_caret_offset,
                isBpm and state.bpm_input_selection_offset or state.duration_input_selection_offset,
                isBpm and state.bpm_input_selection_width or state.duration_input_selection_width,
                isBpm and state.bpm_input_text_width or state.duration_input_text_width,
                false, false,
                isBpm and state.bpm_input_caret_byte_index or state.duration_input_caret_byte_index,
                isBpm and state.bpm_input_anchor_byte_index or state.duration_input_anchor_byte_index)
        else
            button(item, bx, fieldY, childW, childH,
                { layer = (layer or 4) + 3, text_size = fontSize("body") })
        end
    end
end

local function drawProblems(state, x, y, width, layer)
    local rows = state.problems or {}
    local totalRows = num(state.problems_count, #rows)
    local expanded = state.problems_expanded == true
    local rowCount = math.min(LAYOUT.problem_rows, totalRows)
    local problemRowHeight = 40 * ACTIVE_SCALE
    local rowGap = 4 * ACTIVE_SCALE
    local collapsedHeight = 52 * ACTIVE_SCALE
    local h = expanded and (104 * ACTIVE_SCALE + rowCount * (problemRowHeight + rowGap)) or collapsedHeight
    panel(expanded and "editor_problems_expanded" or "editor_problems_collapsed", x, y, width, h,
        nil, layer)
    local summaryY = y + collapsedHeight * 0.5
    local summaryWidth = width - (totalRows > 0 and 210 or 84) * ACTIVE_SCALE
    draw.text(fittedText(state.problems_summary, summaryWidth, fontSize("body")), {
        x = x + 14 * ACTIVE_SCALE, y = summaryY, size = fontSize("body"),
        color = state.problems_errors > 0 and C.error or state.problems_warnings > 0 and C.accent or C.text,
        font = F.regular, anchor = "left", layer = (layer or 4) + 2,
    })
    UI.draw_button({ id = "editor_problems_toggle", x = x + width - 40 * ACTIVE_SCALE, y = y + 8 * ACTIVE_SCALE,
        width = 32 * ACTIVE_SCALE, height = 36 * ACTIVE_SCALE, label = expanded and "−" or "+",
        action = "editor.problems.toggle", font = F.medium, text_size = fontSize("body"),
        layer = (layer or 4) + 3 })
    if totalRows > 0 then
        UI.draw_button({ id = "editor_problems_fix", x = x + width - 166 * ACTIVE_SCALE, y = y + 8 * ACTIVE_SCALE,
            width = 122 * ACTIVE_SCALE, height = 36 * ACTIVE_SCALE, label = "QUICK FIX", action = "editor.problems.quick_fix",
            font = F.medium, text_size = fontSize("small"), layer = (layer or 4) + 3 })
    end
    if expanded then
        local barY = y + 94 * ACTIVE_SCALE
        local rowPitch = problemRowHeight + rowGap
        local listHeight = math.max(1, rowCount * rowPitch - rowGap)
        local listBottom = barY + listHeight
        local scrollMax = num(state.problems_scroll_max, 0)
        local scrollPosition = num(state.problems_scroll, 0)
        local rowPitch = problemRowHeight + rowGap
        local scrollRemainder = scrollPosition % rowPitch
        local listClip = { left = x + 10 * ACTIVE_SCALE, top = barY,
            right = x + width - 28 * ACTIVE_SCALE, bottom = listBottom }
        for slot = 1, rowCount + 1 do
            local issue = rows[slot]
            local rowX = x + 10 * ACTIVE_SCALE
            local rowY = barY + (slot - 1) * rowPitch - scrollRemainder
            local rowBottom = rowY + problemRowHeight
            if issue and rowBottom > barY and rowY < listBottom then
                local rowW = width - 38 * ACTIVE_SCALE
                UI.draw_button({ id = "editor_problem_" .. tostring(issue.index),
                    x = rowX, y = rowY, width = rowW, height = problemRowHeight,
                    action = "editor.problems.row", value = issue.index, label = "",
                    variant = "secondary", accent = true,
                    accent_color = issue.warning and C.accent or C.error,
                    clip = listClip, layer = (layer or 4) + 4 })
                draw.text(fittedMeasuredText(issue.label, rowW - 16 * ACTIVE_SCALE,
                    fontSize("small"), F.regular), {
                    x = rowX + 8 * ACTIVE_SCALE, y = rowY + problemRowHeight * 0.5,
                    size = fontSize("small"), color = C.text, font = F.regular,
                    anchor = "left", clip = listClip, layer = (layer or 4) + 6,
                })
            end
        end
        if scrollMax > 0 then
            local barX = x + width - 18 * ACTIVE_SCALE
            Scroll.draw_bar({ id = "editor_problems_scrollbar", x = barX, y = barY,
                width = 6 * ACTIVE_SCALE, height = listHeight, position = scrollPosition,
                maximum = scrollMax, content_extent = totalRows * rowPitch - rowGap,
                visible_extent = listHeight, minimum_thumb = 24 * ACTIVE_SCALE,
                track_color = C.button, thumb_color = C.accent, layer = (layer or 4) + 4 })
        end
    end
end

local function drawTimeline(state, x, y, width, height, layer)
    local duration = math.max(0.001, num(state.duration_seconds, 1))
    local current = clamp(num(state.play_seconds, 0) / duration, 0, 1)
    local currentSeconds = current * duration
    local trackX = x + 7 * ACTIVE_SCALE
    local traceRight = x + width - 4 * ACTIVE_SCALE
    local top = y + 12 * ACTIVE_SCALE
    local bottom = y + height - 4 * ACTIVE_SCALE
    local trackHeight = math.max(1, bottom - top)
    local routeWidth = math.max(1, 1.2 * ACTIVE_SCALE)
    draw.rect({ x = x, y = y, width = width, height = height,
        color = { r = 12, g = 12, b = 14, a = 150 }, layer = layer or 3 })
    local function timeY(seconds)
        return bottom - clamp(num(seconds, 0) / duration, 0, 1) * trackHeight
    end
    local function traceX(index)
        index = clamp(num(index, 0), 0, 5)
        local side = index < 3 and "left" or "right"
        local localSlot = index % 3
        local innerLeft = trackX + 4 * ACTIVE_SCALE
        local innerRight = traceRight - 4 * ACTIVE_SCALE
        local sideGap = 5 * ACTIVE_SCALE
        local sideWidth = math.max(1, (innerRight - innerLeft - sideGap) * 0.5)
        local groupStart = side == "left" and innerLeft or (innerLeft + sideWidth + sideGap)
        return groupStart + localSlot * sideWidth * 0.5
    end
    local function segment(x1, seconds1, x2, seconds2, color, layerOffset)
        draw.line({ start = { x = x1, y = timeY(seconds1) },
            finish = { x = x2, y = timeY(seconds2) }, width = routeWidth,
            color = color, layer = (layer or 3) + (layerOffset or 3) })
    end
    local function routeRange(route, rangeStart, rangeEnd, color, onlySide)
        route = route or {}
        if #route == 0 or rangeEnd <= rangeStart then return end
        for index, point in ipairs(route) do
            local nextPoint = route[index + 1]
            local startSeconds = math.max(rangeStart, clamp(num(point.seconds, 0), 0, duration))
            local endSeconds = math.min(rangeEnd,
                clamp(nextPoint and num(nextPoint.seconds, duration) or duration, 0, duration))
            if endSeconds > startSeconds then
                if onlySide == nil or onlySide == "left" then
                    segment(traceX(point.left), startSeconds, traceX(point.left), endSeconds, color)
                end
                if onlySide == nil or onlySide == "right" then
                    segment(traceX(point.right), startSeconds, traceX(point.right), endSeconds, color)
                end
            end
            if nextPoint then
                local transition = num(nextPoint.seconds, 0)
                if transition >= rangeStart and transition <= rangeEnd then
                    if onlySide == nil or onlySide == "left" then
                        segment(traceX(point.left), transition, traceX(nextPoint.left), transition, color)
                    end
                    if onlySide == nil or onlySide == "right" then
                        segment(traceX(point.right), transition, traceX(nextPoint.right), transition, color)
                    end
                end
            end
        end
    end
    local function sameSide(a, b, side)
        return a ~= nil and b ~= nil and num(a[side], -1) == num(b[side], -2)
    end

    -- Permanent six-bank rails sit below the colored authored and preview routes.
    for rail = 0, 5 do
        local railX = traceX(rail)
        draw.line({ start = { x = railX, y = timeY(0) },
            finish = { x = railX, y = timeY(duration) }, width = 2.4 * ACTIVE_SCALE,
            color = C.button, layer = (layer or 3) + 1 })
    end
    local intended = state.timeline_intended_route or {}
    local actual = state.timeline_actual_route or {}
    local forecast = state.timeline_forecast_route or {}
    local progressColor = "#34D399"
    local forecastColor = "#F5F8FC"
    local alternateColor = "#F84652"
    local intendedFutureColor = "#F59E0B"
    routeRange(intended, 0, currentSeconds, progressColor, nil)

    -- Actual and intended routes are already time-sorted. Merge their transition
    -- points once, then advance two cursors to sample both states at each boundary.
    -- The previous implementation sorted all boundaries and called a linear
    -- routeStateAt() search repeatedly for every boundary (quadratic in route size).
    local epsilon = 0.0001
    local boundaries = { 0 }
    local actualCursor = 1
    local intendedCursor = 1
    local lastBoundary = 0
    while true do
        local actualPoint = actual[actualCursor]
        local intendedPoint = intended[intendedCursor]
        local actualSeconds = actualPoint and num(actualPoint.seconds, math.huge) or math.huge
        local intendedSeconds = intendedPoint and num(intendedPoint.seconds, math.huge) or math.huge
        local nextSeconds = math.min(actualSeconds, intendedSeconds)
        if nextSeconds == math.huge or nextSeconds >= currentSeconds then
            break
        end
        if nextSeconds > lastBoundary + epsilon then
            boundaries[#boundaries + 1] = nextSeconds
            lastBoundary = nextSeconds
        end
        -- Consume only the points that the last accepted boundary would see.
        -- Using nextSeconds + epsilon here would incorrectly collapse a chain of
        -- close transitions whose total span exceeds the old de-duplication limit.
        local consumeThrough = lastBoundary + epsilon
        while actualCursor <= #actual and num(actual[actualCursor].seconds, math.huge) <= consumeThrough do
            actualCursor = actualCursor + 1
        end
        while intendedCursor <= #intended and num(intended[intendedCursor].seconds, math.huge) <= consumeThrough do
            intendedCursor = intendedCursor + 1
        end
    end
    if currentSeconds > lastBoundary + epsilon then
        boundaries[#boundaries + 1] = currentSeconds
    end

    local sampleActual = {}
    local sampleIntended = {}
    actualCursor = 1
    intendedCursor = 1
    local fallbackState = { left = 1, right = 4 }
    local lastMatches = { left = 0, right = 0 }
    for sampleIndex, seconds in ipairs(boundaries) do
        while actualCursor < #actual and
            num(actual[actualCursor + 1].seconds, 0) <= seconds + epsilon do
            actualCursor = actualCursor + 1
        end
        while intendedCursor < #intended and
            num(intended[intendedCursor + 1].seconds, 0) <= seconds + epsilon do
            intendedCursor = intendedCursor + 1
        end
        local actualState = actual[actualCursor] or fallbackState
        local intendedState = intended[intendedCursor] or fallbackState
        sampleActual[sampleIndex] = actualState
        sampleIntended[sampleIndex] = intendedState
        if sameSide(actualState, intendedState, "left") then
            lastMatches.left = seconds
        end
        if sameSide(actualState, intendedState, "right") then
            lastMatches.right = seconds
        end
    end

    -- The current playhead lookup is kept separate from the final unique
    -- boundary: the old boundary de-duplication intentionally omits a playhead
    -- marker when it is within epsilon of the preceding transition.
    local currentActualCursor = 1
    local currentIntendedCursor = 1
    while currentActualCursor < #actual and
        num(actual[currentActualCursor + 1].seconds, 0) <= currentSeconds + epsilon do
        currentActualCursor = currentActualCursor + 1
    end
    while currentIntendedCursor < #intended and
        num(intended[currentIntendedCursor + 1].seconds, 0) <= currentSeconds + epsilon do
        currentIntendedCursor = currentIntendedCursor + 1
    end
    local currentActual = actual[currentActualCursor] or fallbackState
    local currentIntended = intended[currentIntendedCursor] or fallbackState

    for _, side in ipairs({ "left", "right" }) do
        if not sameSide(currentActual, currentIntended, side) then
            local lastMatch = lastMatches[side]
            for i = 1, #boundaries - 1 do
                local startSeconds = boundaries[i]
                local endSeconds = boundaries[i + 1]
                local actualAtStart = sampleActual[i]
                local intendedAtStart = sampleIntended[i]
                if endSeconds > lastMatch + epsilon and endSeconds > startSeconds and
                    not sameSide(actualAtStart, intendedAtStart, side) then
                    segment(traceX(actualAtStart[side]), math.max(startSeconds, lastMatch),
                        traceX(actualAtStart[side]), endSeconds, alternateColor)
                end
                local actualAtEnd = sampleActual[i + 1]
                if endSeconds > lastMatch + epsilon and
                    (not sameSide(actualAtStart, intendedAtStart, side) or
                     not sameSide(actualAtEnd, sampleIntended[i + 1], side)) then
                    segment(traceX(actualAtStart[side]), endSeconds,
                        traceX(actualAtEnd[side]), endSeconds, alternateColor)
                end
            end
            routeRange(intended, currentSeconds, duration, intendedFutureColor, side)
        end
    end
    routeRange(forecast, currentSeconds, duration, forecastColor, nil)

    local marks = state.timeline_marks or {}
    for i = 1, 5 do
        local ratio = (i - 1) / 4
        local markY = bottom - ratio * trackHeight
        draw.rect({ x = trackX, y = markY, width = traceRight - trackX,
            height = math.max(1, ACTIVE_SCALE), color = C.muted,
            alpha = (i == 1 or i == 5) and 0.35 or 0.18,
            layer = (layer or 3) + 6 })
        draw.text(marks[i] or "00:00.000", {
            x = x + width * 0.5, y = markY, size = fontSize("small"),
            color = (i == 1 or i == 5) and C.text or C.muted, font = F.regular,
            anchor = "center", layer = (layer or 3) + 7,
        })
    end
    local playY = timeY(currentSeconds)
    draw.rect({ x = x, y = playY - 2 * ACTIVE_SCALE, width = width,
        height = 4 * ACTIVE_SCALE, color = "#34D399", alpha = 0.65, layer = (layer or 3) + 8 })
    -- Pointer input is owned by the C# timeline handler. Keeping a second Lua
    -- slider here caused its capture to compete with the C# drag path, so the
    -- visual timeline deliberately has no separate interactive control.
end

local function bottomActionSlots(items, cols)
    local list = items or {}
    local slots = {}
    for index, item in ipairs(list) do
        slots[index] = { item = item, row = 0, col = index - 1 }
    end
    return slots, #list > 0 and 1 or 0
end

local function drawBottomActionButton(item, x, y, width, height, layer)
    if item == nil then return end
    -- Keep the complete label. The shared UI.draw_button helper measures it and
    -- shrinks its font only when the button does not have enough room.
    local textSize = math.min(fontSize("body"), math.max(fontSize("small") * 0.9, width * 0.12))
    button(item, x, y, width, height, { layer = layer or 5, text_size = textSize })
end

local function drawBottomActions(items, x, y, width, layer, cols)
    cols = cols or LAYOUT.bottom_action_columns
    local gap = LAYOUT.bottom_action_gap * ACTIVE_SCALE
    local buttonH = LAYOUT.bottom_action_height * ACTIVE_SCALE
    local itemW = (width - gap * (cols - 1)) / cols
    local slots = bottomActionSlots(items, cols)
    for _, slot in ipairs(slots) do
        drawBottomActionButton(slot.item, x + slot.col * (itemW + gap),
            y + slot.row * (buttonH + gap), itemW, buttonH, layer or 5)
    end
end

local function drawMetaBbCodeContextStrip(caretX, caretY, caretHeight, screenWidth, screenHeight, layer)
    local scale = ACTIVE_SCALE
    local tags = {
        { name = "sub", preview = "[sub]sub[/sub]" },
        { name = "sup", preview = "[sup]sup[/sup]" },
        { name = "b", preview = "[b]b[/b]" },
        { name = "i", preview = "[i]i[/i]" },
        { name = "u", preview = "[u]u[/u]" },
        { name = "s", preview = "[s]s[/s]" },
    }
    local gap = math.max(2 * scale, 3 * scale)
    local padX = 5 * scale
    local padY = 4 * scale
    -- Keep each tag control the same size as a metadata text input field.
    local buttonSize = 46 * scale
    local buttonWidth = buttonSize
    local buttonHeight = buttonSize
    local stripWidth = #tags * buttonWidth + (#tags - 1) * gap
    local stripHeight = buttonHeight
    local panelWidth = stripWidth + padX * 2
    local panelHeight = stripHeight + padY * 2
    local panelX = clamp(caretX - panelWidth * 0.5, 4 * scale,
        math.max(4 * scale, screenWidth - panelWidth - 4 * scale))
    -- The toolbar follows the caret itself, not the pointer used to open it.
    -- Keep it above the caret and clamp only against the screen edge.
    local panelY = clamp(caretY - panelHeight - 7 * scale, 4 * scale,
        math.max(4 * scale, screenHeight - panelHeight - 4 * scale))
    -- Capture the strip's empty padding too, so the metadata field beneath it
    -- does not steal a click intended for the formatter surface.
    ui.button({ id = "editor_meta_bbcode_context_shield", x = panelX, y = panelY,
        width = panelWidth, height = panelHeight, action = "editor.meta.bbcode.panel",
        hit_test_priority = 80 })
    UI.draw_panel({ id = "editor_meta_bbcode_context_panel", x = panelX, y = panelY,
        width = panelWidth, height = panelHeight, color = C.panel, layer = layer })
    draw.rect({ x = panelX, y = panelY, width = panelWidth, height = math.max(2 * scale, 2),
        color = C.accent, layer = layer + 1 })

    -- Match the editable metadata field's text size exactly.
    local tagTextSize = fontSize("small")
    for index, tag in ipairs(tags) do
        local x = panelX + padX + (index - 1) * (buttonWidth + gap)
        local y = panelY + padY
        UI.draw_button({
            id = "editor_meta_bbcode_" .. tag.name,
            x = x, y = y, width = buttonWidth, height = buttonHeight,
            label = "", action = "editor.meta.bbcode", value = tag.name,
            variant = "secondary", accent = true, font = F.medium,
            text_size = tagTextSize, hit_test_priority = 100, layer = layer + 2,
        })
        draw.user_text(tag.preview, {
            x = x + buttonWidth * 0.5, y = y + buttonHeight * 0.5,
            size = tagTextSize,
            color = C.text, font = F.medium, anchor = "center", layer = layer + 5,
        })
    end
end

-- Match settingsMenu's editable value fields: keep the uiStyle field surface,
-- but draw the edited text, selection, and caret separately so the caret does
-- not shift the value while the user types.
drawTextField = function(id, value, action, actionValue, x, y, width, height, layer, focused, editable,
    caretOffset, selectionOffset, selectionWidth, measuredTextWidth, centered, wrapValue, caretByteIndex, anchorByteIndex, userText,
    bbcodeStripOpen, screenWidth, screenHeight, clip, textSizeOverride)
    local display = tostring(value or "")
    local textLeft = x + 10 * ACTIVE_SCALE
    local textLimit = math.max(1, width - 20 * ACTIVE_SCALE)
    local textSize = math.max(fontSize("small"), num(textSizeOverride, 0))
    local lineHeight = math.max(16 * ACTIVE_SCALE, textSize * 1.2)
    if not editable then
        draw.rect({ id = id .. "_readonly", x = x, y = y, width = width, height = height,
            color = C.button, clip = clip, layer = layer })
        if userText and wrapValue then
            local richHeight = draw.measure_user_text_height(display, {
                font = F.regular, size = textSize, max_width = textLimit,
            })
            draw.user_text(display, { x = textLeft, y = y + (height - richHeight) * 0.5, size = textSize,
                max_width = textLimit, wrap = true, color = C.muted,
                font = F.regular, anchor = "top-left", clip = clip, layer = layer + 2 })
        elseif userText then
            draw.user_text(display, { x = textLeft, y = y + height * 0.5, size = textSize,
                max_width = textLimit, color = C.muted,
                font = F.regular, anchor = "left", clip = clip, layer = layer + 2 })
        elseif wrapValue then
            local lines = wrapMeasuredText(display, textLimit, textSize, F.regular)
            local blockHeight = #lines * lineHeight
            local lineY = y + (height - blockHeight) * 0.5
            for _, line in ipairs(lines) do
                draw.text(line, { x = textLeft, y = lineY, size = textSize, color = C.muted,
                    font = F.regular, anchor = "top-left", clip = clip, layer = layer + 2 })
                lineY = lineY + lineHeight
            end
        else
            draw.text(display, {
                x = textLeft, y = y + height * 0.5, size = textSize, color = C.muted,
                font = F.regular, anchor = "left", clip = clip, layer = layer + 2,
            })
        end
        return
    end
    UI.draw_input({
        id = id, x = x, y = y, width = width, height = height,
        label = "",
        text_size = textSize, text_color = C.text,
        font = F.medium, background_color = focused and C.selected or C.button,
        accent = focused, selected = focused,
        action = action, value = actionValue, clip = clip, layer = layer,
    })

    if wrapValue and focused then
        local lines = wrapEditableText(display, textLimit, textSize, F.regular)
        local blockHeight = #lines * lineHeight
        local lineY = y + (height - blockHeight) * 0.5
        local caretByte = clamp(num(caretByteIndex, #display), 0, #display)
        local anchorByte = clamp(num(anchorByteIndex, caretByte), 0, #display)
        local selectionStart = math.min(caretByte, anchorByte)
        local selectionEnd = math.max(caretByte, anchorByte)
        local caretLine, caretLocalByte = nil, 0
        local textHeight = math.min(textSize, math.max(1, height - 8 * ACTIVE_SCALE))

        for lineIndex, line in ipairs(lines) do
            local lineStart = line.start_byte - 1
            local lineEnd = line.end_byte - 1
            local nextStart = line.next_byte - 1
            local currentY = lineY + (lineIndex - 1) * lineHeight
            local visibleSelectionStart = math.max(selectionStart, lineStart)
            local visibleSelectionEnd = math.min(selectionEnd, lineEnd)
            if visibleSelectionEnd > visibleSelectionStart then
                local prefix = string.sub(display, line.start_byte, visibleSelectionStart)
                local selected = string.sub(display, visibleSelectionStart + 1, visibleSelectionEnd)
                local prefixWidth = draw.measure_text(prefix, { font = F.regular, size = textSize })
                local selectedWidth = draw.measure_text(selected, { font = F.regular, size = textSize })
                draw.rect({ x = textLeft + prefixWidth, y = currentY + (lineHeight - textHeight) * 0.5,
                    width = math.max(1, selectedWidth), height = textHeight,
                    color = C.accent_dim, clip = clip, layer = layer + 1 })
            end

            draw.text(line.text, { x = textLeft, y = currentY, size = textSize, color = C.text,
                font = F.regular, anchor = "top-left", clip = clip, layer = layer + 2 })
            if caretByte >= lineStart and caretByte < nextStart then
                caretLine = lineIndex
                caretLocalByte = math.max(0, math.min(caretByte, lineEnd) - lineStart)
            end
        end

        if caretLine == nil then
            caretLine = #lines
            local last = lines[caretLine]
            caretLocalByte = math.max(0, math.min(caretByte, last.end_byte - 1) - (last.start_byte - 1))
        end
        local caretText = lines[caretLine].text
        local caretPrefix = string.sub(caretText, 1, caretLocalByte)
        local caretX = textLeft + draw.measure_text(caretPrefix, { font = F.regular, size = textSize })
        local caretY = lineY + (caretLine - 1) * lineHeight + (lineHeight - textHeight) * 0.5
        draw.rect({ x = caretX, y = caretY, width = 1.5 * ACTIVE_SCALE, height = textHeight,
            color = C.text, clip = clip, layer = layer + 3 })
        if bbcodeStripOpen == true and userText == true then
            drawMetaBbCodeContextStrip(caretX, caretY, textHeight, screenWidth or width, screenHeight or height,
                layer + 10)
        end
        return
    end

    if not focused and userText and wrapValue then
        local richHeight = draw.measure_user_text_height(display, {
            font = F.regular, size = textSize, max_width = textLimit,
        })
        draw.user_text(display, { x = textLeft, y = y + (height - richHeight) * 0.5, size = textSize,
            max_width = textLimit, wrap = true, color = C.text,
            font = F.regular, anchor = "top-left", clip = clip, layer = layer + 2 })
        return
    end

    if not focused and userText then
        draw.user_text(display, { x = textLeft, y = y + height * 0.5, size = textSize,
            max_width = textLimit, color = C.text,
            font = F.regular, anchor = "left", clip = clip, layer = layer + 2 })
        return
    end

    if not focused and wrapValue then
        local lines = wrapMeasuredText(display, textLimit, textSize, F.regular)
        local blockHeight = #lines * lineHeight
        local lineY = y + (height - blockHeight) * 0.5
        for _, line in ipairs(lines) do
            draw.text(line, { x = textLeft, y = lineY, size = textSize, color = C.text,
                font = F.regular, anchor = "top-left", clip = clip, layer = layer + 2 })
            lineY = lineY + lineHeight
        end
        return
    end

    -- When the host supplies caret/anchor byte indices, measure the complete
    -- value and its prefixes with the exact font and size used by draw.text()
    -- below. Host pixel offsets may have been measured at a different logical
    -- size; reusing them here makes the caret drift away from the visible glyphs.
    if caretByteIndex ~= nil then
        local measureOptions = { font = F.regular, size = textSize }
        local function measurePrefix(byteIndex)
            byteIndex = clamp(num(byteIndex, 0), 0, #display)
            return draw.measure_text(string.sub(display, 1, byteIndex), measureOptions)
        end
        local caretByte = clamp(num(caretByteIndex, 0), 0, #display)
        local anchorByte = clamp(num(anchorByteIndex, caretByte), 0, #display)
        local selectionStart = math.min(caretByte, anchorByte)
        local selectionEnd = math.max(caretByte, anchorByte)
        measuredTextWidth = draw.measure_text(display, measureOptions)
        caretOffset = measurePrefix(caretByte)
        selectionOffset = measurePrefix(selectionStart)
        selectionWidth = math.max(0, measurePrefix(selectionEnd) - selectionOffset)
    else
        measuredTextWidth = num(measuredTextWidth, 0)
        if measuredTextWidth <= 0 then
            measuredTextWidth = draw.measure_text(display, { font = F.regular, size = textSize })
        end
    end
    measuredTextWidth = math.min(textLimit, math.max(0, measuredTextWidth))
    if centered then textLeft = x + (width - measuredTextWidth) * 0.5 end
    selectionOffset = num(selectionOffset, 0)
    selectionWidth = num(selectionWidth, 0)
    selectionOffset = clamp(selectionOffset, 0, textLimit)
    selectionWidth = clamp(selectionWidth, 0, textLimit - selectionOffset)
    local textHeight = math.min(textSize, math.max(1, height - 8 * ACTIVE_SCALE))
    local textY = y + height * 0.5
    if focused and selectionWidth > 0 then
        draw.rect({ x = textLeft + selectionOffset, y = textY - textHeight * 0.5,
            width = math.max(1, selectionWidth), height = textHeight,
            color = C.accent_dim, clip = clip, layer = layer + 1 })
    end
    draw.text(display, {
        x = textLeft, y = textY,
        size = textSize, color = C.text,
        font = F.regular, anchor = "left", clip = clip, layer = layer + 2,
    })
    if focused then
        local fallbackCaret = measuredTextWidth
        local caretX = textLeft + clamp(num(caretOffset, fallbackCaret), 0, textLimit)
        local caretY = textY - textHeight * 0.5
        draw.rect({ x = caretX, y = caretY, width = 1.5 * ACTIVE_SCALE, height = textHeight,
            color = C.text, clip = clip, layer = layer + 3 })
        if bbcodeStripOpen == true and userText == true then
            drawMetaBbCodeContextStrip(caretX, caretY, textHeight, screenWidth or width, screenHeight or height,
                layer + 10)
        end
    end
end

local function textField(item, x, y, width, height, layer, wrapValue, screenWidth, screenHeight, clip)
    drawTextField("editor_meta_row_" .. tostring(item.index), item.value,
        item.editable and "editor.meta.row" or "editor.block", item.index,
        x, y, width, height, layer, item.editing == true, item.editable == true,
        item.caret_offset, item.selection_offset, item.selection_width, item.text_width, false, wrapValue == true,
        item.caret_byte_index, item.anchor_byte_index, item.user_text == true,
        item.bbcode_strip_open == true, screenWidth, screenHeight, clip)
end

local metaRowLayoutCache = {}
local metaRowLayoutComputeBudget = math.huge

local function getMetaRowLayout(item, panelW, padding, scale, rowLabelH, rowLabelGap, rowGap)
    local trailing = item.label == "PREVIEW" and (132 * scale) or
        (item.label == "ALBUM" or
            (item.label == "ALBUM BIG" and item.value ~= "Unsupported by TSTS")) and (68 * scale) or (8 * scale)
    local fieldW = math.max(96 * scale, panelW - padding * 2 - trailing - 22 * scale)
    local textSize = fontSize("small")
    local cacheIndex = tonumber(item.index) or tostring(item.label or "")
    local cached = metaRowLayoutCache[cacheIndex]
    if cached and cached.label == item.label and cached.value == item.value and
        cached.kind == item.kind and cached.statsKind == item.stats_kind and
        cached.userText == item.user_text and cached.editing == item.editing and
        cached.fieldW == fieldW and cached.scale == scale and
        cached.rowLabelH == rowLabelH and cached.rowLabelGap == rowLabelGap and
        cached.rowGap == rowGap and cached.textSize == textSize and cached.font == F.regular then
        return cached.layout
    end
    -- First-open layout can involve wrapping long mapper descriptions. Spread
    -- cache misses across frames so opening INFO never measures every field in
    -- one playback frame. Unmeasured rows use the base height until their turn.
    if metaRowLayoutComputeBudget <= 0 then
        local fieldH = item.stats_kind == "combo" and (128 * scale)
            or item.stats_kind == "bank_header" and (36 * scale)
            or (46 * scale)
        return {
            fieldW = fieldW, fieldH = fieldH, labelH = rowLabelH,
            labelGap = rowLabelGap, rowGap = rowGap,
            pitch = rowLabelH + rowLabelGap + fieldH + rowGap,
        }
    end
    metaRowLayoutComputeBudget = metaRowLayoutComputeBudget - 1
    -- The bank labels live in one shared header row; each data row only needs
    -- enough height for its single centered value line.
    local fieldH = item.stats_kind == "combo" and (128 * scale)
        or item.stats_kind == "bank_header" and (36 * scale)
        or item.stats_kind == "bank" and (46 * scale)
        or (46 * scale)
    if item.stats_kind == nil and item.kind ~= "toggle" and item.kind ~= "picker" and item.kind ~= "danger" then
        local textLimit = math.max(1, fieldW - 20 * scale)
        local lineHeight = math.max(16 * scale, textSize * 1.2)
        if item.user_text == true and item.editing ~= true then
            local richHeight = draw.measure_user_text_height(item.value or "", {
                font = F.regular, size = textSize, max_width = textLimit,
            })
            fieldH = math.ceil(math.max(fieldH, richHeight + 12 * scale))
        else
            local lines = item.editing == true
                and wrapEditableText(item.value or "", textLimit, textSize, F.regular)
                or wrapMeasuredText(item.value or "", textLimit, textSize, F.regular)
            fieldH = math.ceil(math.max(fieldH, #lines * lineHeight + 12 * scale))
        end
    end
    local layout = {
        fieldW = fieldW,
        fieldH = fieldH,
        labelH = rowLabelH,
        labelGap = rowLabelGap,
        rowGap = rowGap,
        pitch = rowLabelH + rowLabelGap + fieldH + rowGap,
    }
    metaRowLayoutCache[cacheIndex] = {
        label = item.label,
        value = item.value,
        kind = item.kind,
        statsKind = item.stats_kind,
        userText = item.user_text,
        editing = item.editing,
        fieldW = fieldW,
        scale = scale,
        rowLabelH = rowLabelH,
        rowLabelGap = rowLabelGap,
        rowGap = rowGap,
        textSize = textSize,
        font = F.regular,
        layout = layout,
    }
    return layout
end

local metaLayoutsScratch = {}

local function buildMetaRowLayouts(rows, panelW, padding, scale, rowLabelH, rowLabelGap, rowGap)
    local layouts = metaLayoutsScratch
    -- Compute at most one uncached row per frame. Cached rows are free and do not
    -- consume the budget, so the full list warms progressively without a long
    -- first-open measurement burst.
    metaRowLayoutComputeBudget = 1
    local totalHeight = 0
    for index, item in ipairs(rows) do
        local layout = getMetaRowLayout(item, panelW, padding, scale, rowLabelH, rowLabelGap, rowGap)
        layout.prefixHeight = totalHeight
        layouts[index] = layout
        totalHeight = totalHeight + layout.pitch
    end
    for index = #rows + 1, #layouts do
        layouts[index] = nil
    end
    return layouts, totalHeight
end

local function metaPrefixHeight(layouts, endExclusive)
    local count = math.min(endExclusive or 0, #layouts)
    if count <= 0 then return 0 end
    local last = layouts[count]
    return (last.prefixHeight or 0) + last.pitch
end


local function drawMeta(state, w, h, layer)
    if state.meta_open ~= true then return end
    local scale = ACTIVE_SCALE
    local margin = num(state.meta_panel_margin, 10) * scale
    local panelW = math.min(w - margin * 2,
        math.max(420 * scale, math.min(num(state.meta_panel_width, 660) * scale, 660 * scale, w * 0.60)))
    local panelH = math.max(1, h - margin * 2)
    local x = w - margin - panelW
    local y = margin
    panel("editor_meta", x, y, panelW, panelH, state.meta_title, (layer or 100) + 1)
    UI.draw_button({ id = "editor_meta_close", x = x + panelW - 52 * scale, y = y + 10 * scale,
        width = 42 * scale, height = 42 * scale, label = "X", action = "editor.meta.close", font = F.medium, text_size = fontSize("body"),
        variant = "danger", accent = false, layer = (layer or 100) + 4 })
    UI.draw_button({ id = "editor_meta_exit", x = x + panelW - 134 * scale, y = y + 16 * scale,
        width = 76 * scale, height = 30 * scale, label = "EXIT", action = "editor.meta.exit", font = F.medium, text_size = fontSize("body"),
        variant = "danger", accent = false, layer = (layer or 100) + 4 })

    local difficulties = state.meta_difficulties or {}
    local diffGap = 4 * scale
    local diffW = (panelW - 24 * scale - diffGap * (#difficulties - 1)) / math.max(1, #difficulties)
    for i, item in ipairs(difficulties) do
        button(item, x + 12 * scale + (i - 1) * (diffW + diffGap), y + 80 * scale, diffW, 30 * scale,
            { layer = (layer or 100) + 4, text_size = fontSize("body") })
    end

    local categories = state.meta_categories or {}
    local catGap = 4 * scale
    local catW = (panelW - 24 * scale - catGap * (#categories - 1)) / math.max(1, #categories)
    for i, item in ipairs(categories) do
        button(item, x + 12 * scale + (i - 1) * (catW + catGap), y + 118 * scale, catW, 28 * scale,
            { layer = (layer or 100) + 4, text_size = fontSize("body") })
    end

    local rows = state.meta_rows or {}
    local padding = 12 * scale
    local exportToggleH = 38 * scale
    local exportToggleY = y + panelH - padding - exportToggleH
    local difficultyToggleH = 34 * scale
    local difficultyToggleY = exportToggleY - 6 * scale - difficultyToggleH
    local contentBottom = state.meta_category == "TEST" and (y + panelH - padding) or (difficultyToggleY - padding)
    -- Keep a wider gap below the difficulty/category buttons so the scroll
    -- viewport cannot overlap their hit areas at compact viewport scales.
    -- The bottom edge is intentionally unchanged; only the top inset grows.
    local contentTop = y + 168 * scale
    local rowLabelH = 20 * scale
    local rowLabelGap = 5 * scale
    local baseFieldH = 46 * scale
    local rowGap = 8 * scale
    local rowPitch = rowLabelH + rowLabelGap + baseFieldH + rowGap
    local contentHeight = math.max(0, contentBottom - contentTop)
    local dynamicLayouts, totalRowsHeight
    if state.meta_category ~= "MEDIA" and state.meta_category ~= "TEST" then
        dynamicLayouts, totalRowsHeight = buildMetaRowLayouts(rows, panelW, padding, scale,
            rowLabelH, rowLabelGap, rowGap)
    else
        -- MEDIA uses fixed card positions and TEST lays out its own content. Neither
        -- consumes variable row layouts, so avoid measuring/wrapping metadata values.
        -- Preserve the C#-computed scroll maximum without rebuilding unused row layouts.
        dynamicLayouts = {}
        totalRowsHeight = num(state.meta_scroll_max, 0) + contentHeight
    end
    local contentClip = { left = x + padding, top = contentTop,
        right = x + panelW - padding, bottom = contentBottom }
    -- Expose the exact skin-owned scroll viewport to the editor. C# uses this
    -- registered rectangle for wheel routing and text-field clipping; it must
    -- never guess the Info panel's content coordinates independently.
    ui.button({ id = "editor_meta_scroll_area", x = x + padding, y = contentTop,
        width = math.max(1, panelW - padding * 2), height = contentHeight,
        action = "editor.block", hit_test_priority = -1000 })
    -- Metadata rows use the same continuous pixel offset as the shared
    -- SmoothScrollHandler. Variable-height rows are positioned from their prefix
    -- heights, allowing the viewport to show partial rows at either edge.
    local computedMaximum = math.max(0, totalRowsHeight - contentHeight)
    -- The Lua layout is authoritative for variable-height metadata rows. C# may
    -- skip its duplicate text-measurement pass while this renderer is active.
    -- MEDIA/TEST seed totalRowsHeight from the C# fixed-page extent above, so the
    -- same computed value remains correct for those categories too.
    local maxScrollStart = computedMaximum
    local scrollPosition = clamp(num(state.meta_scroll, 0), 0, maxScrollStart)
    local currentScrollHeight = scrollPosition

    local function drawMetaBankHeader(item, fieldX, fieldY, fieldW, fieldH, drawLayer, clip)
        draw.rect({ id = "editor_meta_stats_" .. tostring(item.index), x = fieldX, y = fieldY,
            width = fieldW, height = fieldH, color = C.button, clip = clip, layer = drawLayer })
        local columns = item.stats_columns or {}
        local cellW = fieldW / 3
        for column = 1, 3 do
            local columnData = columns[column] or {}
            local cx = fieldX + (column - 1) * cellW
            if column > 1 then
                draw.rect({ x = cx, y = fieldY + 1 * scale, width = math.max(1, scale),
                    height = math.max(1, fieldH - 2 * scale), color = C.accent_dim,
                    alpha = 0.75, clip = clip, layer = drawLayer + 1 })
            end
            draw.text(tostring(columnData.label or ({ "1K", "2K", "3K" })[column]), {
                x = cx + cellW * 0.5, y = fieldY + fieldH * 0.5,
                size = fontSize("small"), color = C.muted, font = F.medium,
                anchor = "center", clip = clip, layer = drawLayer + 2,
            })
        end
    end

    local function drawMetaBankStats(item, fieldX, fieldY, fieldW, fieldH, drawLayer, clip)
        draw.rect({ id = "editor_meta_stats_" .. tostring(item.index), x = fieldX, y = fieldY,
            width = fieldW, height = fieldH, color = C.button, clip = clip, layer = drawLayer })
        local columns = item.stats_columns or {}
        local cellW = fieldW / 3
        for column = 1, 3 do
            local columnData = columns[column] or {}
            local cx = fieldX + (column - 1) * cellW
            if column > 1 then
                draw.rect({ x = cx, y = fieldY + 1 * scale, width = math.max(1, scale),
                    height = math.max(1, fieldH - 2 * scale), color = C.accent_dim,
                    alpha = 0.75, clip = clip, layer = drawLayer + 1 })
            end
            draw.text(tostring(columnData.value or "0"), {
                x = cx + cellW * 0.5, y = fieldY + fieldH * 0.5,
                size = fontSize("small"), color = C.text, font = F.medium,
                anchor = "center", clip = clip, layer = drawLayer + 2,
            })
        end
    end

    local function drawMetaComboDistribution(item, fieldX, fieldY, fieldW, fieldH, drawLayer, clip)
        draw.rect({ id = "editor_meta_stats_combo", x = fieldX, y = fieldY,
            width = fieldW, height = fieldH, color = C.button, clip = clip, layer = drawLayer })
        local headerBandHeight = 30 * scale
        local items = item.combo_items or {}
        local total = math.max(0, num(item.combo_total, 0))
        local totalText = string.format("%.0f", total)
        local groupedTotal = totalText:reverse():gsub("(%d%d%d)", "%1,"):reverse():gsub("^,", "")
        local tag = "TOTAL " .. groupedTotal .. " (INTENDED ROUTE ONLY)"
        local tagSize = fontSize("small")
        tag = fittedMeasuredText(tag, math.max(1, fieldW - 16 * scale), tagSize, F.regular)
        draw.text(tag, {
            x = fieldX + fieldW - 8 * scale, y = fieldY + headerBandHeight * 0.5,
            size = tagSize, color = C.muted, font = F.regular,
            anchor = "right", clip = clip, layer = drawLayer + 2,
        })

        -- Keep the legend colors fixed so each note type has the same meaning
        -- in both the distribution bar and its labels.
        local colors = { "#60A5FA", "#FB923C", "#22B981", "#FACC15", "#A3E635", "#FF4DB8" }
        local barX = fieldX + 9 * scale
        local barY = fieldY + headerBandHeight
        local barW = math.max(1, fieldW - 18 * scale)
        local barH = math.max(3, 9 * scale)
        draw.rect({ x = barX, y = barY, width = barW, height = barH,
            color = C.panel, clip = clip, layer = drawLayer + 1 })
        if total > 0 then
            local cursorX = barX
            local remaining = barW
            local visible = {}
            for index = 1, #items do
                if num(items[index].count, 0) > 0 then visible[#visible + 1] = index end
            end
            for visibleIndex, itemIndex in ipairs(visible) do
                local itemWidth = visibleIndex == #visible and remaining or
                    math.floor(barW * num(items[itemIndex].count, 0) / total + 0.5)
                itemWidth = clamp(itemWidth, 0, remaining)
                if itemWidth > 0 then
                    draw.rect({ x = cursorX, y = barY, width = itemWidth, height = barH,
                        color = colors[itemIndex], clip = clip, layer = drawLayer + 2 })
                end
                cursorX = cursorX + itemWidth
                remaining = remaining - itemWidth
            end
        end

        local horizontalPadding = 8 * scale
        local columnGap = 6 * scale
        local itemW = (fieldW - horizontalPadding * 2 - columnGap) / 2
        local itemH = 24 * scale
        local rowGap = 3 * scale
        local swatchSize = 7 * scale
        local swatchGap = 6 * scale
        local textPaddingRight = 8 * scale
        for index, comboItem in ipairs(items) do
            local column = (index - 1) % 2
            local row = math.floor((index - 1) / 2)
            local ix = fieldX + horizontalPadding + column * (itemW + columnGap)
            local iy = fieldY + 44 * scale + row * (itemH + rowGap)
            -- Each legend entry gets its own padded surface. Text and swatch
            -- share the same vertical center instead of relying on fixed offsets.
            draw.rect({ x = ix, y = iy, width = itemW, height = itemH,
                color = C.panel, alpha = 0.9, clip = clip, layer = drawLayer + 1 })
            draw.rect({ x = ix + 8 * scale, y = iy + (itemH - swatchSize) * 0.5,
                width = swatchSize, height = swatchSize,
                color = colors[index] or C.accent, clip = clip, layer = drawLayer + 2 })
            local count = num(comboItem.count, 0)
            local percent = total > 0 and (count * 100 / total) or 0
            local summary = string.format("%s  %s  (%.1f%%)", tostring(comboItem.label or ""),
                tostring(count), percent)
            local textX = ix + 8 * scale + swatchSize + swatchGap
            local textWidth = math.max(1, itemW - (textX - ix) - textPaddingRight)
            summary = fittedMeasuredText(summary, textWidth, fontSize("small"), F.regular)
            draw.text(summary, { x = textX, y = iy + itemH * 0.5,
                size = fontSize("small"), color = C.text, font = F.regular,
                anchor = "left", clip = clip, layer = drawLayer + 3 })
        end
    end

    local function drawMetaRow(item, rowY, rowLayout, clip)
        if not item then return end
        local wrapValue = rowLayout ~= nil
        if not rowLayout then
            local trailing = item.label == "PREVIEW" and (132 * scale) or
                (item.label == "ALBUM" or
                    (item.label == "ALBUM BIG" and item.value ~= "Unsupported by TSTS")) and (68 * scale) or (8 * scale)
            rowLayout = { fieldW = math.max(96 * scale, panelW - padding * 2 - trailing - 22 * scale), fieldH = baseFieldH }
        end
        label(item.label, x + padding, rowY, fontSize("small"), C.muted, nil, (layer or 100) + 4, nil, clip)
        local fieldY = rowY + rowLabelH + rowLabelGap
        local fieldX = x + padding
        local fieldW = rowLayout.fieldW
        local fieldH = rowLayout.fieldH
        if item.stats_kind == "combo" then
            drawMetaComboDistribution(item, fieldX, fieldY, fieldW, fieldH, (layer or 100) + 5, clip)
        elseif item.stats_kind == "bank_header" then
            drawMetaBankHeader(item, fieldX, fieldY, fieldW, fieldH, (layer or 100) + 5, clip)
        elseif item.stats_kind == "bank" then
            drawMetaBankStats(item, fieldX, fieldY, fieldW, fieldH, (layer or 100) + 5, clip)
        elseif item.kind == "danger" then
            if state.meta_delete_enabled == true then
                UI.draw_button({ id = "editor_meta_delete_difficulty", x = fieldX, y = fieldY,
                    width = fieldW, height = fieldH, label = item.label,
                    action = "editor.meta.delete_confirm", variant = "danger", accent = false,
                    font = F.medium, text_size = fontSize("small"), clip = clip, layer = (layer or 100) + 8 })
            else
                draw.rect({ id = "editor_meta_delete_difficulty_disabled", x = fieldX, y = fieldY,
                    width = fieldW, height = fieldH, color = C.button, alpha = 0.65, clip = clip, layer = (layer or 100) + 8 })
                draw.text(item.label, { x = fieldX + fieldW * 0.5, y = fieldY + fieldH * 0.5,
                    size = fontSize("small"), color = C.muted, font = F.regular,
                    anchor = "center", clip = clip, layer = (layer or 100) + 9 })
            end
        elseif item.kind == "toggle" or item.kind == "picker" then
            local isElementPicker = item.label == "ELEMENT"
            local variant = isElementPicker and "secondary" or
                (item.variant or (item.selected and "primary" or "secondary"))
            UI.draw_button({ id = "editor_meta_row_" .. tostring(item.index),
                x = fieldX, y = fieldY, width = fieldW, height = fieldH,
                label = item.value, action = "editor.meta.row", value = item.index,
                -- Opening the element list must not turn this button into a danger,
                -- success, or info button. Keep the body neutral in every state.
                selected = (not isElementPicker) and item.selected == true,
                variant = variant, accent = isElementPicker or variant == "secondary",
                accent_color = isElementPicker and item.element_color or nil,
                accent_hover_color = isElementPicker and item.element_hover_color or nil,
                background_color = isElementPicker and C.button or nil,
                font = (not isElementPicker and item.selected) and F.medium or F.regular,
                text_size = fontSize("small"), clip = clip, layer = (layer or 100) + 5 })
        else
            textField(item, fieldX, fieldY, fieldW, fieldH, (layer or 100) + 5, wrapValue, w, h, clip)
        end
        if item.label == "PREVIEW" then
            UI.draw_button({ id = "editor_meta_preview_edit", x = x + panelW - 130 * scale, y = fieldY,
                width = 58 * scale, height = fieldH, label = "EDIT",
                action = "editor.meta.preview_edit", font = F.medium, text_size = fontSize("small"),
                clip = clip, layer = (layer or 100) + 7 })
            UI.draw_button({ id = "editor_meta_preview_play", x = x + panelW - 64 * scale, y = fieldY,
                width = 58 * scale, height = fieldH, label = state.meta_preview_playing and "STOP" or "PLAY",
                action = "editor.meta.preview_play", font = F.medium, text_size = fontSize("small"),
                clip = clip, layer = (layer or 100) + 7 })
        elseif item.label == "ALBUM" then
            UI.draw_button({ id = "editor_meta_album", x = x + panelW - 70 * scale, y = fieldY,
                width = 58 * scale, height = fieldH, label = "PICK",
                action = "editor.meta.media_album", font = F.medium, text_size = fontSize("small"),
                clip = clip, layer = (layer or 100) + 7 })
        elseif item.label == "ALBUM BIG" and item.value ~= "Unsupported by TSTS" then
            UI.draw_button({ id = "editor_meta_album_big", x = x + panelW - 70 * scale, y = fieldY,
                width = 58 * scale, height = fieldH, label = "PICK",
                action = "editor.meta.media_album_big", font = F.medium, text_size = fontSize("small"),
                clip = clip, layer = (layer or 100) + 7 })
        end
    end

    if state.meta_category == "TEST" then
        local textWidth = math.max(1, panelW - padding * 2)
        local textX = x + padding
        local bodySize = fontSize("body")
        local smallSize = fontSize("small")
        local bodyLineHeight = math.max(18 * scale, bodySize * 1.35)
        local smallLineHeight = math.max(16 * scale, smallSize * 1.4)
        local bodyLayer = (layer or 100) + 5
        local labelLayer = (layer or 100) + 4
        local testButtonY = contentBottom - 38 * scale - 8 * scale
        local adbEnabled = state.meta_test_adb_enabled == true
        local legacyEnabled = state.meta_test_legacy_enabled == true
        local textY = contentTop + 2 * scale

        local function drawWrappedValue(value, size, color, font, lineHeight, drawLayer)
            local wrapped = wrapMeasuredText(value, textWidth, size, font)
            for lineIndex, line in ipairs(wrapped) do
                draw.text(line, {
                    x = textX, y = textY + (lineIndex - 1) * lineHeight,
                    size = size, color = color, font = font,
                    anchor = "top-left", layer = drawLayer or bodyLayer })
            end
            textY = textY + #wrapped * lineHeight + 5 * scale
        end

        local function drawTestField(caption, value, color, font)
            label(caption, textX, textY, smallSize, C.muted, nil, labelLayer)
            textY = textY + math.max(17 * scale, smallSize * 1.3)
            drawWrappedValue(value, bodySize, color, font or F.regular, bodyLineHeight, bodyLayer)
        end

        label("LOCAL TEST", textX, contentTop + 2 * scale, fontSize("body"), C.text, nil, labelLayer + 1)
        local adbControlY = contentTop + 28 * scale
        local modeGap = 8 * scale
        local modeButtonWidth = math.max(1, (textWidth - modeGap) / 2)
        UI.draw_button({ id = "editor_lan_adb_toggle", x = textX, y = adbControlY,
            width = modeButtonWidth, height = 34 * scale,
            label = adbEnabled and "USE ADB: ON" or "USE ADB: OFF",
            action = "editor.lan_test.adb.toggle", enabled = state.meta_test_busy ~= true,
            variant = adbEnabled and "primary" or "secondary",
            font = F.medium, text_size = fontSize("small"), layer = bodyLayer + 2 })
        UI.draw_button({ id = "editor_lan_legacy_toggle", x = textX + modeButtonWidth + modeGap, y = adbControlY,
            width = modeButtonWidth, height = 34 * scale,
            label = legacyEnabled and "LEGACY: ON" or "LEGACY: OFF",
            action = "editor.lan_test.legacy.toggle",
            enabled = state.meta_test_busy ~= true and state.meta_test_running ~= true,
            variant = legacyEnabled and "primary" or "secondary",
            font = F.medium, text_size = fontSize("small"), layer = bodyLayer + 2 })
        textY = adbControlY + 40 * scale

        label("TEST SEGMENT", textX, textY, smallSize, C.muted, nil, labelLayer, F.medium)
        textY = textY + 27 * scale
        drawWrappedValue("START  " .. tostring(state.meta_test_segment_start_label or "0 ticks · 0.000s"),
            smallSize, C.text, F.regular, smallLineHeight, bodyLayer)
        drawWrappedValue("END  " .. tostring(state.meta_test_segment_end_label or "0 ticks · 0.000s"),
            smallSize, C.text, F.regular, smallLineHeight, bodyLayer)
        drawWrappedValue("LENGTH  " .. tostring(state.meta_test_segment_length or "Full chart · 0 ticks · 0.000s"),
            smallSize, C.accent, F.medium, smallLineHeight, bodyLayer)
        local segmentGap = 5 * scale
        local segmentButtonW = (textWidth - segmentGap * 2) / 3
        local segmentButtonY = textY
        local segmentEnabled = state.meta_test_segment_controls_enabled == true
        UI.draw_button({ id = "editor_lan_test_segment_start", x = textX, y = segmentButtonY,
            width = segmentButtonW, height = 29 * scale,
            label = state.meta_test_segment_start_pending and "PICK START" or "SET START",
            action = "editor.lan_test.segment.set_start", enabled = segmentEnabled,
            variant = state.meta_test_segment_start_pending and "primary" or "secondary",
            font = F.medium, text_size = fontSize("small"), layer = bodyLayer + 2 })
        UI.draw_button({ id = "editor_lan_test_segment_end", x = textX + segmentButtonW + segmentGap, y = segmentButtonY,
            width = segmentButtonW, height = 29 * scale,
            label = state.meta_test_segment_end_pending and "PICK END" or "SET END",
            action = "editor.lan_test.segment.set_end", enabled = segmentEnabled,
            variant = state.meta_test_segment_end_pending and "primary" or "secondary",
            font = F.medium, text_size = fontSize("small"), layer = bodyLayer + 2 })
        UI.draw_button({ id = "editor_lan_test_segment_clear", x = textX + (segmentButtonW + segmentGap) * 2, y = segmentButtonY,
            width = segmentButtonW, height = 29 * scale, label = "CLEAR",
            action = "editor.lan_test.segment.clear", enabled = segmentEnabled and state.meta_test_segment_clear_enabled == true,
            variant = "danger", font = F.medium, text_size = fontSize("small"), layer = bodyLayer + 2 })
        textY = segmentButtonY + 37 * scale

        drawTestField("STATUS", state.meta_test_status or "Not running",
            state.meta_test_running and C.accent or C.text, F.medium)
        local musicStatus = state.meta_test_music_available and "Ready" or "Missing — import music in MEDIA first"
        drawTestField("MUSIC", musicStatus,
            state.meta_test_music_available and C.text or C.error, F.regular)
        drawTestField("AVAILABLE CHARTS", state.meta_test_chart_summary or "No charts exported", C.text, F.regular)
        drawTestField(adbEnabled and "ADB ENDPOINT" or "LAN ADDRESS",
            (state.meta_test_address and state.meta_test_address ~= "" and state.meta_test_address) or (adbEnabled and "ADB forwarding is set up when a device connects" or "Shown after the server starts"),
            C.text, F.regular)
        if adbEnabled then
            drawTestField("ADB", state.meta_test_adb_status or "Starting", C.accent, F.medium)
            -- Local beatmap testing must be enabled in ReSONANCE for both ADB and LAN.
            -- Keep this notice in the ADB section of the actual Lua menu skin.
            drawWrappedValue("Enable Local beatmap testing in your ReSONANCE account settings.",
                smallSize, C.text, F.medium, smallLineHeight, bodyLayer)
            if state.meta_test_adb_details and state.meta_test_adb_details ~= "" then
                drawWrappedValue(state.meta_test_adb_details, smallSize, C.muted, F.regular, smallLineHeight, bodyLayer)
            end
            drawWrappedValue("USB: Enable Developer Options and USB debugging, connect your phone with a data-capable cable, then accept the debugging prompt.",
                smallSize, C.muted, F.regular, smallLineHeight, bodyLayer)
            local devices = state.meta_test_adb_devices or {}
            for i = 1, math.min(#devices, 2) do
                local entry = tostring(devices[i])
                local serial = string.match(entry, "^([^ ]+)") or ""
                local wireless = string.find(serial, ":", 1, true) ~= nil or
                    string.find(serial, "_adb-tls-connect._tcp", 1, true) ~= nil
                local rowY = textY
                draw.text(fittedMeasuredText(entry, textWidth - (wireless and 112 * scale or 8 * scale),
                    smallSize, F.regular), { x = textX, y = rowY + 16 * scale, size = smallSize,
                    color = C.text, font = F.regular, anchor = "left", layer = bodyLayer + 1 })
                if wireless then
                    UI.draw_button({ id = "editor_lan_adb_disconnect_" .. tostring(i),
                        x = textX + textWidth - 104 * scale, y = rowY + 2 * scale,
                        width = 104 * scale, height = 30 * scale, label = "DISCONNECT",
                        action = "editor.lan_test.adb.disconnect", value = serial,
                        variant = "danger", font = F.medium, text_size = fontSize("small"), layer = bodyLayer + 3 })
                end
                textY = textY + 34 * scale
            end
        end
        if state.meta_test_details and state.meta_test_details ~= "" then
            drawWrappedValue(state.meta_test_details, smallSize, C.muted, F.regular, smallLineHeight, bodyLayer)
        end
        if state.meta_test_data_stale == true then
            drawWrappedValue("TEST DATA CHANGED — refresh before the next play.", smallSize,
                C.warning or C.accent, F.medium, smallLineHeight, (layer or 100) + 6)
        end
        if not adbEnabled then
            drawWrappedValue("Enable Local beatmap testing in your ReSONANCE account settings.",
                smallSize, C.text, F.medium, smallLineHeight, bodyLayer)
            drawWrappedValue("Keep the phone and PC on the same private Wi-Fi; allow TCP/UDP 8765 in Windows Firewall.",
                smallSize, C.muted, F.regular, smallLineHeight, bodyLayer)
        end

        -- Keep actions docked to the bottom of the panel; text above can wrap freely.
        if state.meta_test_running == true then
            local gap = 8 * scale
            local half = (panelW - padding * 2 - gap) / 2
            UI.draw_button({ id = "editor_lan_test_refresh", x = x + padding, y = testButtonY,
                width = half, height = 38 * scale,
                label = state.meta_test_busy and "REFRESHING..." or "REFRESH TEST DATA",
                action = "editor.lan_test.refresh", enabled = state.meta_test_refresh_enabled == true,
                variant = "secondary", font = F.medium, text_size = fontSize("small"), layer = (layer or 100) + 7 })
            UI.draw_button({ id = "editor_lan_test_stop", x = x + padding + half + gap, y = testButtonY,
                width = half, height = 38 * scale, label = "STOP", action = "editor.lan_test.stop",
                enabled = state.meta_test_stop_enabled == true, variant = "danger", font = F.medium,
                text_size = fontSize("small"), layer = (layer or 100) + 7 })
        else
            UI.draw_button({ id = "editor_lan_test_start", x = x + padding, y = testButtonY,
                width = math.max(1, panelW - padding * 2), height = 38 * scale,
                label = state.meta_test_busy and "PREPARING..." or "START LOCAL TEST",
                action = "editor.lan_test.start", enabled = state.meta_test_start_enabled == true,
                variant = "success", font = F.medium, text_size = fontSize("body"), layer = (layer or 100) + 7 })
        end
    elseif state.meta_category == "MEDIA" then
        -- Keep music and preview controls first. VIDEO is intentionally omitted
        -- from its old metadata row and is presented below the album cards.
        if rows[1] then drawMetaRow(rows[1], contentTop) end

        local innerWidth = math.max(1, panelW - padding * 2)
        local volumeBlockHeight = 52 * scale
        local volumeLabelY = contentTop + rowPitch
        local audioAvailable = state.meta_music_audio_available == true
        local volume = clamp(num(state.meta_music_volume_pending,
            num(state.meta_music_volume, 100)), 0, 100)
        local volumeLabel = audioAvailable
            and ("MUSIC VOLUME  " .. tostring(math.floor(volume + 0.5)) .. "%")
            or "MUSIC VOLUME  NO AUDIO"
        label(volumeLabel, x + padding, volumeLabelY, fontSize("small"), C.muted, nil, (layer or 100) + 4)

        local volumeSliderY = volumeLabelY + 22 * scale
        local volumeSliderH = 26 * scale
        local volumeRatio = volume / 100
        local volumeBarY = volumeSliderY + volumeSliderH * 0.5 - 3 * scale
        draw.rect({ x = x + padding, y = volumeBarY, width = innerWidth,
            height = 6 * scale, color = C.hover, layer = (layer or 100) + 5 })
        if audioAvailable then
            if volumeRatio > 0 then
                draw.rect({ x = x + padding, y = volumeBarY, width = innerWidth * volumeRatio,
                    height = 6 * scale, color = C.accent, layer = (layer or 100) + 6 })
            end
            local thumbX = clamp(x + padding + innerWidth * volumeRatio - 7 * scale,
                x + padding, x + padding + innerWidth - 14 * scale)
            draw.rect({ x = thumbX, y = volumeSliderY + 2 * scale,
                width = 14 * scale, height = 22 * scale,
                color = C.text, layer = (layer or 100) + 7 })
            ui.slider({ id = "editor_meta_music_volume_slider",
                x = x + padding, y = volumeSliderY, width = innerWidth, height = volumeSliderH,
                min = 0, max = 100, step = 1,
                action = "editor.meta.music_volume.change",
                release_action = "editor.meta.music_volume.apply" })
        end

        -- rows[2] is the legacy VIDEO row. Its action now lives beneath the album
        -- artwork so the media workflow reads MUSIC → PREVIEW → ALBUM → VIDEO.
        if rows[3] then drawMetaRow(rows[3], contentTop + rowPitch + volumeBlockHeight) end

        local exportVideoY = contentTop + 2 * rowPitch + volumeBlockHeight
        UI.draw_button({ id = "editor_meta_visualizer_settings",
            x = x + padding, y = exportVideoY,
            width = innerWidth, height = 34 * scale,
            label = "VISUALIZER",
            action = "editor.meta.visualizer_settings",
            enabled = state.meta_preview_visualizer_enabled == true,
            variant = "secondary", accent = true,
            font = F.medium, text_size = fontSize("small"),
            layer = (layer or 100) + 7 })

        local album = rows[4]
        local albumBig = rows[5]
        local hasBigAlbum = albumBig ~= nil
        local cardGap = hasBigAlbum and (16 * scale) or 0
        local cardWidth = hasBigAlbum and math.max(1, (innerWidth - cardGap) / 2) or innerWidth
        local cardTop = exportVideoY + 42 * scale
        local videoBlockHeight = 80 * scale
        local cardHeight = math.max(1, contentBottom - cardTop - videoBlockHeight)

        local function drawAlbumCard(item, cardX, cardW, buttonId, action)
            if not item then return end
            label(item.label, cardX, cardTop, fontSize("small"), C.muted, nil, (layer or 100) + 4)
            local frameSize = math.max(1, math.min(220 * scale, cardW - 20 * scale,
                cardHeight - 92 * scale))
            local frameX = cardX + (cardW - frameSize) * 0.5
            local frameY = cardTop + 34 * scale
            local frameId = buttonId .. "_artwork_frame"
            -- Keep the artwork frame ID distinct from UI.draw_button's generated
            -- `<button id>_frame` ID for the SET/CHANGE IMAGE button below.
            draw.rect({ id = frameId, x = frameX, y = frameY,
                width = frameSize, height = frameSize, color = C.button,
                anchor = "top-left", layer = (layer or 100) + 5 })
            local edge = math.max(1, 2 * scale)
            local artwork = game.album
            if buttonId == "editor_meta_album_big" then artwork = game.album_big end
            if artwork ~= nil then
                local imageSize = math.max(1, frameSize - edge * 2)
                local sourceWidth = math.max(1, num(artwork.width, imageSize))
                local sourceHeight = math.max(1, num(artwork.height, imageSize))
                local fitScale = math.min(imageSize / sourceWidth, imageSize / sourceHeight)
                local imageWidth = sourceWidth * fitScale
                local imageHeight = sourceHeight * fitScale
                draw.sprite(artwork, {
                    parent = frameId,
                    x = edge + (imageSize - imageWidth) * 0.5,
                    y = edge + (imageSize - imageHeight) * 0.5,
                    width = imageWidth, height = imageHeight,
                    anchor = "top-left", layer = (layer or 100) + 5,
                })
            else
                local hasArtwork = tostring(item.value or ""):find("change", 1, true) ~= nil
                local placeholder = hasArtwork and "IMAGE PREVIEW UNAVAILABLE" or "NO IMAGE SET"
                -- Wrap the complete message into centered lines. Avoid a scissor
                -- clip here: every line is already measured to fit inside the frame,
                -- and clipping was making the placeholder look like it was cropped.
                local placeholderWidth = math.max(1, frameSize - edge * 2 - 16 * scale)
                local placeholderHeight = math.max(1, frameSize - edge * 2 - 12 * scale)
                local placeholderSize = fontSize("small")
                local placeholderLineHeight = placeholderSize * 1.2
                local placeholderLines = wrapMeasuredText(placeholder, placeholderWidth,
                    placeholderSize, F.regular)
                local function placeholderLinesFit()
                    for _, line in ipairs(placeholderLines) do
                        if draw.measure_text(line, { font = F.regular, size = placeholderSize }) > placeholderWidth then
                            return false
                        end
                    end
                    return true
                end
                while (#placeholderLines * placeholderLineHeight > placeholderHeight or not placeholderLinesFit()) and
                    placeholderSize > 8 * scale do
                    placeholderSize = math.max(8 * scale, placeholderSize * 0.9)
                    placeholderLineHeight = placeholderSize * 1.2
                    placeholderLines = wrapMeasuredText(placeholder, placeholderWidth,
                        placeholderSize, F.regular)
                end
                local firstLineY = frameSize * 0.5 - (#placeholderLines - 1) * placeholderLineHeight * 0.5
                for lineIndex, line in ipairs(placeholderLines) do
                    draw.text(line, {
                        parent = frameId,
                        x = frameSize * 0.5,
                        y = firstLineY + (lineIndex - 1) * placeholderLineHeight,
                        size = placeholderSize, color = C.muted,
                        font = F.regular, anchor = "center",
                        layer = (layer or 100) + 5,
                    })
                end
            end
            draw.rect({ parent = frameId, x = 0, y = 0, width = frameSize, height = edge,
                color = C.accent, layer = (layer or 100) + 6 })
            draw.rect({ parent = frameId, x = 0, y = frameSize - edge, width = frameSize, height = edge,
                color = C.accent, layer = (layer or 100) + 6 })
            draw.rect({ parent = frameId, x = 0, y = 0, width = edge, height = frameSize,
                color = C.accent, layer = (layer or 100) + 6 })
            draw.rect({ parent = frameId, x = frameSize - edge, y = 0, width = edge, height = frameSize,
                color = C.accent, layer = (layer or 100) + 6 })
            ui.button({ id = buttonId .. "_frame_input", parent = frameId,
                x = 0, y = 0, width = frameSize, height = frameSize, action = action })
            UI.draw_button({ id = buttonId, x = cardX + 8 * scale,
                y = frameY + frameSize + 8 * scale, width = math.max(1, cardW - 16 * scale),
                height = 34 * scale,
                label = tostring(item.value or ""):find("change", 1, true) and "CHANGE IMAGE" or "SET IMAGE",
                action = action, font = F.medium, text_size = fontSize("small"),
                layer = (layer or 100) + 7 })
            return frameY + frameSize + 42 * scale
        end

        local albumBottom = cardTop
        if hasBigAlbum then
            albumBottom = math.max(
                drawAlbumCard(album, x + padding, cardWidth, "editor_meta_album", "editor.meta.media_album") or cardTop,
                drawAlbumCard(albumBig, x + padding + cardWidth + cardGap, cardWidth,
                    "editor_meta_album_big", "editor.meta.media_album_big") or cardTop)
        else
            albumBottom = drawAlbumCard(album, x + padding, innerWidth,
                "editor_meta_album", "editor.meta.media_album") or cardTop
        end

        local videoTop = albumBottom + 10 * scale
        label("BACKGROUND VIDEO", x + padding, videoTop, fontSize("small"), C.muted,
            nil, (layer or 100) + 4, F.medium, contentClip)
        draw.text(state.meta_video_available == true and "A background video is attached to this song"
                or "No background video selected", {
            x = x + padding, y = videoTop + 19 * scale,
            size = fontSize("small"), color = C.muted, font = F.regular,
            anchor = "top-left", clip = contentClip, layer = (layer or 100) + 5,
        })
        if state.meta_video_available == true then
            local videoButtonGap = 8 * scale
            local videoButtonWidth = math.max(1, (innerWidth - videoButtonGap) * 0.5)
            UI.draw_button({ id = "editor_meta_background_video_import",
                x = x + padding, y = videoTop + 39 * scale,
                width = videoButtonWidth, height = 34 * scale,
                label = "CHANGE VIDEO", action = "editor.meta.media_video",
                variant = "secondary", accent = true, font = F.medium,
                text_size = fontSize("small"), clip = contentClip, layer = (layer or 100) + 8 })
            UI.draw_button({ id = "editor_meta_background_video_remove",
                x = x + padding + videoButtonWidth + videoButtonGap, y = videoTop + 39 * scale,
                width = videoButtonWidth, height = 34 * scale,
                label = "REMOVE VIDEO", action = "editor.meta.media_video_remove",
                variant = "danger", accent = false, font = F.medium,
                text_size = fontSize("small"), clip = contentClip, layer = (layer or 100) + 8 })
        else
            UI.draw_button({ id = "editor_meta_background_video_import",
                x = x + padding, y = videoTop + 39 * scale,
                width = innerWidth, height = 34 * scale,
                label = "IMPORT VIDEO", action = "editor.meta.media_video",
                variant = "primary", accent = true, font = F.medium,
                text_size = fontSize("small"), clip = contentClip, layer = (layer or 100) + 8 })
        end
    else
        for index = 1, #rows do
            local rowY = contentTop + metaPrefixHeight(dynamicLayouts, index - 1) - currentScrollHeight
            if rowY >= contentBottom then break end
            local item = rows[index]
            local rowLayout = dynamicLayouts[index]
            local rowBottom = rowY + rowLayout.pitch
            if rowBottom > contentTop and rowY < contentBottom then
                drawMetaRow(item, rowY, rowLayout, contentClip)
            end
        end

        if maxScrollStart > 0 and contentHeight > 0 then
            local barX = x + panelW - padding - 10 * scale
            Scroll.draw_bar({ id = "editor_meta_scrollbar", x = barX + 4 * scale, y = contentTop,
                width = 5 * scale, height = contentHeight, position = scrollPosition,
                maximum = maxScrollStart, content_extent = totalRowsHeight,
                visible_extent = contentHeight, minimum_thumb = 30 * scale,
                track_color = C.button, thumb_color = C.accent, layer = (layer or 100) + 6 })
        end
    end

    if state.meta_category ~= "TEST" then
    local difficultyToggleLabel = tostring(state.meta_difficulty_label or "DIFFICULTY") ..
        (state.meta_difficulty_enabled and "  ENABLED" or "  DISABLED")
    if state.meta_difficulty_has_chart == false then
        draw.rect({ id = "editor_meta_difficulty_toggle_disabled", x = x + padding, y = difficultyToggleY,
            width = math.max(1, panelW - padding * 2), height = difficultyToggleH,
            color = C.button, alpha = 0.75, layer = (layer or 100) + 6 })
        draw.text(difficultyToggleLabel, { x = x + panelW * 0.5, y = difficultyToggleY + difficultyToggleH * 0.5,
            size = fontSize("small"), color = C.muted, font = F.regular, anchor = "center",
            layer = (layer or 100) + 7 })
    else
        UI.draw_button({ id = "editor_meta_difficulty_toggle", x = x + padding, y = difficultyToggleY,
            width = math.max(1, panelW - padding * 2), height = difficultyToggleH,
            label = difficultyToggleLabel, action = "editor.meta.difficulty_toggle",
            variant = state.meta_difficulty_enabled and "success" or "danger",
            font = F.medium, text_size = fontSize("small"), layer = (layer or 100) + 6 })
    end
    UI.draw_button({ id = "editor_meta_export_toggle", x = x + padding, y = exportToggleY,
        width = math.max(1, panelW - padding * 2), height = exportToggleH, label = "EXPORT",
        action = "editor.meta.export_toggle", font = F.medium, text_size = fontSize("body"),
        layer = (layer or 100) + 6 })
    end

    -- Register the element options after the rows, scrollbar, and export controls.
    -- Expanded options can overlap those controls, and the UI dispatcher gives
    -- the last registered overlapping control priority.
    if state.meta_element_open == true then
        local rows = state.meta_rows or {}
        for index = 1, #rows do
            local item = rows[index]
            local rowY = contentTop + metaPrefixHeight(dynamicLayouts, index - 1) - currentScrollHeight
            if rowY >= contentBottom then break end
            if item and item.label == "ELEMENT" then
                local rowLayout = dynamicLayouts[index]
                -- Keep the dropdown attached to its field, but do not let it
                -- escape the scroll viewport while its row is only partly visible.
                if rowY >= contentTop and rowY + rowLayout.pitch <= contentBottom then
                    local fieldY = rowY + rowLabelH + rowLabelGap
                    local fieldX = x + padding
                    local fieldW = rowLayout.fieldW
                    local fieldH = rowLayout.fieldH
                    local options = state.meta_element_options or {}
                    local elementGap = 4 * scale
                    for optionIndex, option in ipairs(options) do
                        button(option, fieldX,
                            fieldY + fieldH + 2 * scale + (optionIndex - 1) * (28 * scale + elementGap),
                            fieldW, 28 * scale,
                            { layer = (layer or 100) + 12, text_size = fontSize("small"), hit_test_priority = 50,
                              variant = "secondary", selected_visual = false, background_color = C.button,
                              accent_color = option.element_color, accent_hover_color = option.element_hover_color })
                    end
                end
                break
            end
        end
    end
    drawPreviewEditor(state, w, h, (layer or 100) + 20)
end


local function drawDeleteDifficultyPopup(state, w, h, layer)
    if state.meta_delete_confirm_open ~= true then return end
    UI.draw_confirmation({
        id = "editor_delete_difficulty",
        width = w, height = h,
        scale = ACTIVE_SCALE,
        layer = layer or 170,
        style = "song_select_confirm",
        title = "DELETE DIFFICULTY?",
        message = "This marks the chart for deletion. Its file will be removed when you save.",
        cancel_label = "CANCEL",
        confirm_label = "DELETE",
        cancel_action = "editor.meta.delete_cancel",
        dismiss_action = "editor.meta.delete_cancel",
        confirm_action = "editor.meta.delete_yes",
        cancel_variant = "secondary",
        confirm_variant = "danger",
    })
end

local function drawCreateDifficultyPopup(state, w, h, layer)
    if state.meta_create_confirm_open ~= true then return end
    local difficulty = tostring(state.meta_create_difficulty_label or "difficulty")
    UI.draw_confirmation({
        id = "editor_create_difficulty",
        width = w, height = h,
        scale = ACTIVE_SCALE,
        layer = layer or 180,
        style = "song_select_confirm",
        title = "CREATE DIFFICULTY?",
        message = "Create an empty " .. difficulty .. " chart file now? You can add notes afterward.",
        cancel_label = "CANCEL",
        confirm_label = "CREATE",
        cancel_action = "editor.meta.create_cancel",
        dismiss_action = "editor.meta.create_cancel",
        confirm_action = "editor.meta.create_yes",
        cancel_variant = "secondary",
        confirm_variant = "success",
    })
end

local function drawPreviewWrappedText(text, x, y, width, height, size, color, layer, font)
    local lines = wrapMeasuredText(text, width, size, font or F.regular)
    local linePitch = size + 3 * ACTIVE_SCALE
    local maxLines = math.max(1, math.floor((height + 3 * ACTIVE_SCALE) / linePitch))
    local clipped = #lines > maxLines
    while #lines > maxLines do table.remove(lines) end
    if clipped and #lines > 0 then
        lines[#lines] = fittedMeasuredText(lines[#lines] .. "...", width, size, font or F.regular)
    end

    local blockHeight = #lines * size + math.max(0, #lines - 1) * (3 * ACTIVE_SCALE)
    local textY = y + math.max(0, (height - blockHeight) * 0.5)
    local clip = { left = x, top = y, right = x + width, bottom = y + height }
    for index, line in ipairs(lines) do
        label(line, x, textY + (index - 1) * linePitch, size, color, nil, layer, font or F.regular, clip)
    end
end

local function previewRulerTime(seconds, includeHours, interval)
    seconds = math.max(0, num(seconds, 0))
    if interval ~= nil and interval < 1 then
        local decimals = interval < 0.1 and 2 or 1
        local totalMinutes = math.floor(seconds / 60)
        local secondsInMinute = seconds - totalMinutes * 60
        local format = decimals == 2 and "%02.2f" or "%02.1f"
        local secondsText = string.format(format, secondsInMinute)
        if includeHours then
            return string.format("%d:%02d:%s", math.floor(totalMinutes / 60), totalMinutes % 60, secondsText)
        end
        return tostring(totalMinutes) .. ":" .. secondsText
    end

    local whole = math.floor(seconds + 0.0001)
    local minutes = math.floor(whole / 60)
    local remaining = whole % 60
    if includeHours then
        return string.format("%d:%02d:%02d", math.floor(whole / 3600), minutes % 60, remaining)
    end
    return tostring(minutes) .. ":" .. string.format("%02d", remaining)
end

local function previewRulerInterval(duration, width)
    if duration <= 0 then return 1 end
    local targetTicks = clamp(width / 105, 3, 12)
    local raw = math.max(0.05, duration / targetTicks)
    local magnitude = 10 ^ math.floor(math.log(raw) / math.log(10))
    local normalized = raw / magnitude
    local nice = normalized <= 1 and 1 or (normalized <= 2 and 2 or (normalized <= 5 and 5 or 10))
    return nice * magnitude
end

local function previewProgressTime(seconds)
    local milliseconds = math.max(0, math.floor(num(seconds, 0) * 1000 + 0.5))
    local minutes = math.floor(milliseconds / 60000)
    local remainingSeconds = math.floor(milliseconds / 1000) % 60
    local remainingMilliseconds = milliseconds % 1000
    return string.format("%02d:%02d:%03d", minutes, remainingSeconds, remainingMilliseconds)
end

local function drawPreviewTimeRuler(x, y, width, height, sourceDuration, viewStart, viewDuration, scale, layer)
    if sourceDuration <= 0 or width <= 0 or viewDuration <= 0 then return end
    viewStart = clamp(viewStart, 0, sourceDuration)
    local viewEnd = math.min(sourceDuration, viewStart + viewDuration)
    local interval = previewRulerInterval(viewDuration, width)
    local includeHours = sourceDuration >= 3600
    local firstTick = math.ceil((viewStart - 0.000001) / interval) * interval
    local tickCount = math.min(240, math.floor((viewEnd - firstTick) / interval) + 1)
    local labelSize = math.max(fontSize("small"), 11 * scale)
    for index = 0, tickCount - 1 do
        local seconds = firstTick + index * interval
        if seconds > viewEnd + 0.0001 then break end
        local tickX = x + width * clamp((seconds - viewStart) / viewDuration, 0, 1)
        draw.rect({ x = tickX, y = y + height - 10 * scale,
            width = math.max(2, 2 * scale), height = 10 * scale,
            color = { r = 112, g = 124, b = 138, a = 235 }, layer = layer })
        draw.text(previewRulerTime(seconds, includeHours, interval), {
            x = tickX, y = y + height * 0.38, size = labelSize,
            color = C.text, font = F.medium, anchor = "center", layer = layer + 1,
        })
    end
end

local function registerPreviewHitbox(id, x, y, width, height)
    -- Skin hitbox contract consumed by C#:
    -- editor_preview_dialog_hitbox, editor_preview_ruler_hitbox,
    -- editor_preview_timeline_hitbox, editor_preview_start_marker_hitbox,
    -- editor_preview_playhead_marker_hitbox, editor_preview_end_marker_hitbox,
    -- and editor_preview_{play,pause,stop,save,close}_hitbox. The START and
    -- END text fields register separately through ui.input().
    -- A custom skin can place every region independently; C# reads these
    -- registered rectangles instead of assuming the Default skin's layout.
    -- These controls draw nothing; the modal handles input before the regular
    -- chart-editor UI dispatcher gets a chance to see these regions.
    ui.button({ id = id, x = x, y = y, width = math.max(1, width),
        height = math.max(1, height), action = "editor.block", hit_test_priority = 1000 })
end

-- The native waveform path consumes the retained C# envelope directly and
-- submits all visible columns in one GPU primitive batch. No per-column Lua
-- tables, MoonSharp property reads, or SpriteBatch.Draw calls are needed.
local previewWaveformNormalColor = { r = 135, g = 155, b = 176, a = 225 }
local previewWaveformSelectedColor = { r = 112, g = 229, b = 196, a = 245 }

local function drawPreviewWaveform(state, x, y, width, height, duration, scale, layer)
    draw.rect({ x = x, y = y, width = width, height = height,
        color = { r = 9, g = 12, b = 15, a = 255 }, layer = layer })

    local viewStart = clamp(num(state.preview_view_start, 0), 0, math.max(0, duration))
    local viewDuration = math.max(0.000001, num(state.preview_view_duration, duration))
    local viewEnd = math.min(duration, viewStart + viewDuration)
    viewDuration = math.max(0.000001, viewEnd - viewStart)
    local startSeconds = num(state.preview_start, 0)
    local endSeconds = num(state.preview_end, duration)
    local playheadSeconds = num(state.preview_playhead, startSeconds)
    local startRatio = (startSeconds - viewStart) / viewDuration
    local endRatio = (endSeconds - viewStart) / viewDuration
    local playheadRatio = (playheadSeconds - viewStart) / viewDuration
    local selectionStart = x + width * clamp(startRatio, 0, 1)
    local selectionEnd = x + width * clamp(endRatio, 0, 1)
    if endSeconds > viewStart and startSeconds < viewEnd and selectionEnd > selectionStart then
        draw.rect({ x = selectionStart, y = y, width = selectionEnd - selectionStart, height = height,
            color = { r = 35, g = 135, b = 112, a = 55 }, layer = layer + 1 })
    end

    local centerY = y + height * 0.5
    draw.rect({ x = x, y = centerY, width = width, height = math.max(2, 2 * scale),
        color = { r = 80, g = 89, b = 99, a = 190 }, layer = layer + 2 })

    if state.preview_waveform_ready == true and duration > 0
        and type(draw.waveform_batch_fast) == "function" then
        draw.waveform_batch_fast({
            x = x, y = y, width = width, height = height,
            duration = duration, view_start = viewStart, view_duration = viewDuration,
            selection_start = startSeconds, selection_end = endSeconds,
            vertical_inset = 8 * scale,
            normal_color = previewWaveformNormalColor,
            selected_color = previewWaveformSelectedColor,
            layer = layer + 3,
        })
    else
        local message = state.preview_waveform_building == true and "BUILDING WAVEFORM..."
            or (state.preview_source_ready == true and "WAVEFORM UNAVAILABLE" or "WAITING FOR AUDIO...")
        draw.text(message, { x = x + width * 0.5, y = centerY,
            size = math.max(fontSize("heading"), 16 * scale), color = C.muted, font = F.medium,
            anchor = "center", layer = layer + 3 })
    end

    local startVisible = startSeconds >= viewStart and startSeconds <= viewEnd
    local endVisible = endSeconds >= viewStart and endSeconds <= viewEnd
    local playheadVisible = playheadSeconds >= viewStart and playheadSeconds <= viewEnd
    local startBeforeView = startSeconds < viewStart
    local startAfterView = startSeconds > viewEnd
    local endBeforeView = endSeconds < viewStart
    local endAfterView = endSeconds > viewEnd
    local startX = x + width * startRatio
    local endX = x + width * endRatio
    local playheadX = x + width * playheadRatio
    local startColor = { r = 251, g = 146, b = 60, a = 255 }
    local endColor = { r = 239, g = 68, b = 68, a = 255 }
    local playheadColor = { r = 250, g = 204, b = 21, a = 255 }
    local markerWidth = math.max(5, 5 * scale)
    local markerOutline = math.max(2, 2 * scale)

    if startVisible then
        draw.rect({ x = startX - markerWidth * 0.5 - markerOutline, y = y - 8 * scale,
            width = markerWidth + markerOutline * 2, height = height + 16 * scale,
            color = { r = 4, g = 7, b = 10, a = 245 }, layer = layer + 4 })
        draw.rect({ x = startX - markerWidth * 0.5, y = y - 8 * scale,
            width = markerWidth, height = height + 16 * scale, color = startColor, layer = layer + 5 })
    end
    if endVisible then
        draw.rect({ x = endX - markerWidth * 0.5 - markerOutline, y = y - 8 * scale,
            width = markerWidth + markerOutline * 2, height = height + 16 * scale,
            color = { r = 4, g = 7, b = 10, a = 245 }, layer = layer + 4 })
        draw.rect({ x = endX - markerWidth * 0.5, y = y - 8 * scale,
            width = markerWidth, height = height + 16 * scale, color = endColor, layer = layer + 5 })
    end
    if playheadVisible then
        draw.rect({ x = playheadX - 2 * scale, y = y - 8 * scale,
            width = math.max(4, 4 * scale), height = height + 16 * scale,
            color = { r = 4, g = 7, b = 10, a = 245 }, layer = layer + 6 })
        draw.rect({ x = playheadX - 1 * scale, y = y - 8 * scale,
            width = math.max(2, 2 * scale), height = height + 16 * scale,
            color = playheadColor, layer = layer + 7 })
    end

    -- Larger, easy-to-grab marker heads sit just outside the waveform frame.
    -- When a marker is outside the zoomed window, pin its head to the nearest
    -- edge so it remains visible and can be dragged back into the current view.
    local handleW = 34 * scale
    local handleH = 18 * scale
    local startHandleX = startVisible and startX
        or (startBeforeView and (x + handleW * 0.5) or (x + width - handleW * 0.5))
    local endHandleX = endVisible and endX
        or (endBeforeView and (x + handleW * 0.5) or (x + width - handleW * 0.5))
    draw.rect({ x = startHandleX - handleW * 0.5 - markerOutline, y = y - 12 * scale,
        width = handleW + markerOutline * 2, height = handleH + markerOutline * 2,
        color = { r = 4, g = 7, b = 10, a = 255 }, layer = layer + 8 })
    draw.rect({ x = startHandleX - handleW * 0.5, y = y - 12 * scale,
        width = handleW, height = handleH, color = startColor, layer = layer + 9 })
    draw.rect({ x = endHandleX - handleW * 0.5 - markerOutline, y = y + height - 6 * scale,
        width = handleW + markerOutline * 2, height = handleH + markerOutline * 2,
        color = { r = 4, g = 7, b = 10, a = 255 }, layer = layer + 8 })
    draw.rect({ x = endHandleX - handleW * 0.5, y = y + height - 6 * scale,
        width = handleW, height = handleH, color = endColor, layer = layer + 9 })
    if playheadVisible then
        draw.rect({ x = playheadX - 7 * scale, y = centerY - 11 * scale,
            width = 14 * scale, height = 22 * scale,
            color = { r = 4, g = 7, b = 10, a = 255 }, layer = layer + 9 })
        draw.rect({ x = playheadX - 5 * scale, y = centerY - 9 * scale,
            width = 10 * scale, height = 18 * scale, color = playheadColor, layer = layer + 10 })
    end

    local markerLabelSize = math.max(fontSize("small"), 11 * scale)
    local startTagY = y + 8 * scale
    local endTagY = y + height - 30 * scale
    local startTagText = startBeforeView and "START <" or (startAfterView and "START >" or "START")
    local endTagText = endBeforeView and "END <" or (endAfterView and "END >" or "END")
    local startTagWidth = 104 * scale
    local endTagWidth = 84 * scale
    local startTagX = clamp(startHandleX, x + startTagWidth * 0.5, x + width - startTagWidth * 0.5)
    local endTagX = clamp(endHandleX, x + endTagWidth * 0.5, x + width - endTagWidth * 0.5)
    draw.rect({ x = startTagX - startTagWidth * 0.5, y = startTagY, width = startTagWidth,
        height = 26 * scale, color = { r = 6, g = 9, b = 12, a = 225 }, layer = layer + 10 })
    draw.text(startTagText, { x = startTagX, y = startTagY + 13 * scale, size = markerLabelSize,
        color = startColor, font = F.medium, anchor = "center", layer = layer + 11 })
    draw.rect({ x = endTagX - endTagWidth * 0.5, y = endTagY, width = endTagWidth,
        height = 26 * scale, color = { r = 6, g = 9, b = 12, a = 225 }, layer = layer + 10 })
    draw.text(endTagText, { x = endTagX, y = endTagY + 13 * scale, size = markerLabelSize,
        color = endColor, font = F.medium, anchor = "center", layer = layer + 11 })

    local timeY = y + height + 12 * scale
    local timeSize = math.max(fontSize("small"), 11 * scale)
    -- These outer landmarks always describe the full source song, independent
    -- of the current zoom/pan window. The ruler above shows the zoomed section.
    draw.text(previewProgressTime(0), {
        x = x, y = timeY, size = timeSize, color = C.muted,
        font = F.medium, anchor = "top-left", layer = layer + 11,
    })
    draw.text(previewProgressTime(duration), {
        x = x + width, y = timeY, size = timeSize, color = C.muted,
        font = F.medium, anchor = "top-right", layer = layer + 11,
    })
    local currentTime = tostring(state.preview_playhead_timecode or previewProgressTime(playheadSeconds))
    local selectedEndTime = tostring(state.preview_end_timecode or previewProgressTime(endSeconds))
    draw.text(currentTime .. " / " .. selectedEndTime, {
        x = x + width * 0.5, y = timeY, size = timeSize,
        color = playheadColor, font = F.medium, anchor = "top", layer = layer + 12,
    })

    draw.rect({ x = x, y = y, width = width, height = math.max(2, 2 * scale),
        color = { r = 61, g = 70, b = 80, a = 255 }, layer = layer + 13 })
    draw.rect({ x = x, y = y + height - 2 * scale, width = width, height = math.max(2, 2 * scale),
        color = { r = 61, g = 70, b = 80, a = 255 }, layer = layer + 13 })
    draw.rect({ x = x, y = y, width = math.max(2, 2 * scale), height = height,
        color = { r = 61, g = 70, b = 80, a = 255 }, layer = layer + 13 })
    draw.rect({ x = x + width - 2 * scale, y = y, width = math.max(2, 2 * scale), height = height,
        color = { r = 61, g = 70, b = 80, a = 255 }, layer = layer + 13 })

    -- Make the marker hit areas wider than the visible heads. They remain tied
    -- to the pinned edge handles while their actual times are outside the view.
    local hitWidth = math.min(width, math.max(128 * scale, 72))
    local startBandH = height / 3
    local headExtension = 22 * scale
    local function markerHitX(centerX)
        return clamp(centerX - hitWidth * 0.5, x, x + width - hitWidth)
    end
    registerPreviewHitbox("editor_preview_timeline_hitbox", x, y, width, height)
    -- START/END hit regions follow their visible heads, including edge-pinned
    -- handles when the actual marker lies outside the zoomed waveform window.
    local startHeadHitY = y - headExtension
    local startHeadHitBottom = math.max(y + startBandH, y + 42 * scale)
    registerPreviewHitbox("editor_preview_start_marker_hitbox",
        markerHitX(startHandleX), startHeadHitY, hitWidth, startHeadHitBottom - startHeadHitY)
    if playheadVisible then
        registerPreviewHitbox("editor_preview_playhead_marker_hitbox",
            markerHitX(playheadX), y + startBandH, hitWidth, startBandH)
    end
    local endHeadHitY = math.min(endTagY - 10 * scale, y + height - startBandH - 38 * scale)
    local endHeadHitBottom = y + height + 24 * scale
    registerPreviewHitbox("editor_preview_end_marker_hitbox",
        markerHitX(endHandleX), endHeadHitY, hitWidth, endHeadHitBottom - endHeadHitY)
end

function drawPreviewEditor(state, w, h, layer)
    if state.preview_editor_open ~= true or state.preview_tick_pick_active == true then return end
    local scale = math.max(0.55, math.min(w / 1920, h / 1080))
    local margin = 18 * scale
    local panelW = math.min(w - margin * 2, LAYOUT.preview_width * scale)
    local panelH = math.min(h - margin * 2, LAYOUT.preview_height * scale)
    local x = (w - panelW) * 0.5
    local y = (h - panelH) * 0.5
    local baseLayer = layer or 130
    ui.button({ id = "editor_preview_backdrop", x = 0, y = 0, width = w, height = h,
        action = "editor.block" })
    draw.rect({ x = 0, y = 0, width = w, height = h,
        color = { r = 0, g = 0, b = 0, a = 185 }, layer = baseLayer })
    registerPreviewHitbox("editor_preview_dialog_hitbox", x, y, panelW, panelH)
    local panelTitle = "MUSIC PREVIEW"
    panel("editor_preview_panel", x, y, panelW, panelH, panelTitle, baseLayer + 1)

    local duration = math.max(0, num(state.preview_duration, 0))
    local sourceLoading = state.preview_source_loading == true
    local sourceReady = state.preview_source_ready == true
    local sourceFailed = state.preview_source_failed == true
    local subtitle = duration > 0
        and "PICK beside START/END selects a chart tick • Drag marker heads to set range • Wheel zoom • Trackpad / Shift+wheel / middle-drag pan • Click waveform to seek • Space play/stop • Shift+Space pause."
        or (sourceLoading
            and "Preparing full song audio. The waveform and preview controls will unlock when it is ready."
            or sourceFailed
                and "Music could not be prepared. Re-import the song audio to try again."
                or "Import the full song audio first to enable preview editing.")
    drawPreviewWrappedText(subtitle, x + 32 * scale, y + 76 * scale,
        panelW - 64 * scale, 48 * scale, math.max(fontSize("body"), 12 * scale), C.muted,
        baseLayer + 3, F.regular)

    local side = LAYOUT.preview_side_margin * scale
    local timelineX = x + 56 * scale
    local timelineW = math.max(1, panelW - 112 * scale)
    local rulerY = y + LAYOUT.preview_ruler_y * scale
    local rulerH = LAYOUT.preview_ruler_height * scale
    local timelineY = y + LAYOUT.preview_timeline_y * scale
    local timelineH = LAYOUT.preview_timeline_height * scale
    drawPreviewTimeRuler(timelineX, rulerY, timelineW, rulerH, duration,
        num(state.preview_view_start, 0), num(state.preview_view_duration, duration), scale, baseLayer + 3)
    registerPreviewHitbox("editor_preview_ruler_hitbox", timelineX, rulerY, timelineW, rulerH)
    drawPreviewWaveform(state, timelineX, timelineY, timelineW, timelineH,
        duration, scale, baseLayer + 4)

    local inputY = y + LAYOUT.preview_input_y * scale
    local inputGap = 32 * scale
    local inputW = math.max(1, (panelW - side * 2 - inputGap * 2) / 3)
    local inputH = 56 * scale
    local labelSize = math.max(fontSize("body"), 12 * scale)
    local startX = x + side
    local endX = startX + inputW + inputGap
    local durationX = endX + inputW + inputGap
    local labelTop = inputY - 34 * scale
    local labelBottom = inputY - 3 * scale
    local pickGap = 8 * scale
    local pickW = 68 * scale
    local timeInputW = math.max(1, inputW - pickGap - pickW)
    local startPickX = startX + timeInputW + pickGap
    local endPickX = endX + timeInputW + pickGap
    local startLabelClip = { left = startX, top = labelTop,
        right = startX + inputW, bottom = labelBottom }
    local endLabelClip = { left = endX, top = labelTop,
        right = endX + inputW, bottom = labelBottom }
    local durationLabelClip = { left = durationX, top = labelTop,
        right = durationX + inputW, bottom = labelBottom }
    label("START", startX, labelTop, labelSize, C.muted,
        nil, baseLayer + 3, F.medium, startLabelClip)
    label("END", endX, labelTop, labelSize, C.muted,
        nil, baseLayer + 3, F.medium, endLabelClip)
    label("DURATION", durationX, labelTop, labelSize, C.muted,
        nil, baseLayer + 3, F.medium, durationLabelClip)
    drawTextField("editor_preview_start_input", state.preview_start_text or "0.000",
        "editor.preview.focus_start", nil, startX, inputY, timeInputW, inputH,
        baseLayer + 5, state.preview_start_focused == true, sourceReady,
        state.preview_start_caret_offset, state.preview_start_selection_offset,
        state.preview_start_selection_width, state.preview_start_text_width,
        nil, nil, state.preview_start_caret_byte_index, state.preview_start_anchor_byte_index,
        nil, nil, nil, nil, nil, labelSize)
    drawTextField("editor_preview_end_input", state.preview_end_text or "0.000",
        "editor.preview.focus_end", nil, endX, inputY, timeInputW, inputH,
        baseLayer + 5, state.preview_end_focused == true, sourceReady,
        state.preview_end_caret_offset, state.preview_end_selection_offset,
        state.preview_end_selection_width, state.preview_end_text_width,
        nil, nil, state.preview_end_caret_byte_index, state.preview_end_anchor_byte_index,
        nil, nil, nil, nil, nil, labelSize)
    drawTextField("editor_preview_duration_input", state.preview_selected_duration_text or "0.000",
        nil, nil, durationX, inputY, inputW, inputH,
        baseLayer + 5, false, false,
        nil, nil, nil, nil, nil, nil, nil, nil, nil, nil, nil, nil, nil, labelSize)
    local pickButtonH = inputH
    local pickButtonW = pickW
    button({ id = "editor_preview_pick_start", label = "PICK", action = "editor.block", enabled = sourceReady,
        selected = state.preview_tick_pick_target == "START" },
        startPickX, inputY, pickButtonW, pickButtonH,
        { layer = baseLayer + 6, text_size = math.max(fontSize("small"), 10 * scale),
            hit_test_priority = 1120 })
    button({ id = "editor_preview_pick_end", label = "PICK", action = "editor.block", enabled = sourceReady,
        selected = state.preview_tick_pick_target == "END" },
        endPickX, inputY, pickButtonW, pickButtonH,
        { layer = baseLayer + 6, text_size = math.max(fontSize("small"), 10 * scale),
            hit_test_priority = 1120 })
    registerPreviewHitbox("editor_preview_pick_start_hitbox", startPickX, inputY, pickButtonW, pickButtonH)
    registerPreviewHitbox("editor_preview_pick_end_hitbox", endPickX, inputY, pickButtonW, pickButtonH)

    local buttonGap = 12 * scale
    local buttonY = y + panelH - 78 * scale
    local buttonPad = 30 * scale
    local buttonW = math.floor((panelW - buttonPad * 2 - buttonGap * 4) / 5)
    local buttonH = 54 * scale
    local buttons = {
        { id = "editor_preview_play", label = "PLAY", action = "editor.block", enabled = sourceReady and state.preview_playing ~= true },
        { id = "editor_preview_pause", label = "PAUSE", action = "editor.block",
            enabled = sourceReady and state.preview_playing == true, selected = state.preview_playing == true },
        { id = "editor_preview_stop", label = "STOP", action = "editor.block", enabled = sourceReady },
        { id = "editor_preview_save", label = "SAVE", action = "editor.block",
            enabled = sourceReady and num(state.preview_end, duration) > num(state.preview_start, 0) },
        { id = "editor_preview_close", label = "CLOSE", action = "editor.block", enabled = true },
    }
    local hitboxIds = {
        "editor_preview_play_hitbox", "editor_preview_pause_hitbox", "editor_preview_stop_hitbox",
        "editor_preview_save_hitbox", "editor_preview_close_hitbox",
    }
    for index, item in ipairs(buttons) do
        local buttonX = x + buttonPad + (index - 1) * (buttonW + buttonGap)
        button(item, buttonX, buttonY, buttonW, buttonH,
            { layer = baseLayer + 5, text_size = math.max(fontSize("body"), 13 * scale),
                hit_test_priority = 1100 })
        registerPreviewHitbox(hitboxIds[index], buttonX, buttonY, buttonW, buttonH)
    end

    if state.preview_message ~= nil and state.preview_message ~= "" then
        local messageX = x + 32 * scale
        local messageY = inputY + inputH + 12 * scale
        local messageWidth = panelW - 64 * scale
        local messageHeight = math.max(1, buttonY - messageY - 12 * scale)
        drawPreviewWrappedText(state.preview_message, messageX, messageY, messageWidth, messageHeight,
            math.max(fontSize("body"), 11 * scale), C.text, baseLayer + 4, F.regular)
    end
end

local function drawInfo(state, x, y, width, problemsY, layer, screenWidth)
    if state.hud_visible ~= true then return end
    local lineGap = 30 * ACTIVE_SCALE
    local infoLines = {
        { state.hud_line, C.text },
        { state.selection_line, state.selection_active and C.accent or C.muted },
        { state.play_status, state.playing and C.accent or C.muted },
    }
    for i, item in ipairs(infoLines) do
        if item[1] and item[1] ~= "" then
            draw.text(fittedText(item[1], width, fontSize("body")), {
                x = x, y = y + (i - 1) * lineGap, size = fontSize("body"),
                color = item[2], font = F.regular, anchor = "top-left", layer = layer,
            })
        end
    end

    local debugLines = state.score_debug_lines or {}
    local debugY = y + #infoLines * lineGap + 4 * ACTIVE_SCALE
    for i, line in ipairs(debugLines) do
        draw.text(fittedText(line, width, fontSize("small")), {
            x = x, y = debugY + (i - 1) * 26 * ACTIVE_SCALE, size = fontSize("small"),
            color = i == 4 and C.text or C.muted, font = F.regular,
            anchor = "top-left", layer = layer,
        })
    end
    local superLines = state.super_flick_debug_lines or {}
    local superY = debugY + #debugLines * 26 * ACTIVE_SCALE
    for i, line in ipairs(superLines) do
        draw.text(fittedText(line, width, fontSize("small")), {
            x = x, y = superY + (i - 1) * 26 * ACTIVE_SCALE, size = fontSize("small"),
            color = i == 1 and C.accent or C.muted, font = F.regular,
            anchor = "top-left", layer = layer,
        })
    end

    local bottomLines = {}
    if state.source_name and state.source_name ~= "" then
        table.insert(bottomLines, { text = state.source_name, color = C.muted })
    end
    if state.status_message and state.status_message ~= "" then
        table.insert(bottomLines, { text = state.status_message, color = C.text })
    end
    if #bottomLines == 0 then return end

    -- Status/source info is not part of the Problems panel: give it the remaining
    -- screen width, then wrap it into as many lines as needed instead of ellipsizing.
    local rightMargin = LAYOUT.margin * ACTIVE_SCALE
    local bottomWidth = math.max(width, (tonumber(screenWidth) or (x + width)) - x - rightMargin)
    local textSize = fontSize("small")
    local wrappedGroups = {}
    local totalHeight = 0
    local lineHeight = math.max(20 * ACTIVE_SCALE, textSize * 1.4)
    for _, item in ipairs(bottomLines) do
        local lines = wrapMeasuredText(item.text, bottomWidth, textSize, F.regular)
        table.insert(wrappedGroups, { lines = lines, color = item.color })
        totalHeight = totalHeight + #lines * lineHeight
    end
    if #wrappedGroups > 1 then totalHeight = totalHeight + (#wrappedGroups - 1) * 4 * ACTIVE_SCALE end

    local bottomY = problemsY - totalHeight - 8 * ACTIVE_SCALE
    for groupIndex, group in ipairs(wrappedGroups) do
        for _, line in ipairs(group.lines) do
            draw.text(line, {
                x = x, y = bottomY, size = textSize, color = group.color,
                font = F.regular, anchor = "top-left", layer = layer,
            })
            bottomY = bottomY + lineHeight
        end
        if groupIndex < #wrappedGroups then bottomY = bottomY + 4 * ACTIVE_SCALE end
    end
end

local function drawAuxDebug(state, w, margin, actionX, scale)
    if state.aux_debug_visible ~= true then return end
    local lines = state.aux_debug_lines or {}
    local panelW = math.min(620 * scale, w - margin * 2)
    local x = math.max(margin, actionX - panelW - 12 * scale)
    local y = 116 * scale
    local rowHeight = 28 * scale
    local contentRows = 2 + math.max(1, #lines)
    local panelH = 24 * scale + contentRows * rowHeight + 12 * scale
    UI.draw_panel({ id = "editor_aux_debug", x = x, y = y,
        width = panelW, height = panelH, color = C.panel, alpha = 0.97, layer = 30 })
    draw.text(fittedText(state.aux_debug_title, panelW - 24 * scale, fontSize("body")), {
        x = x + 12 * scale, y = y + 8 * scale,
        size = fontSize("body"), color = C.accent, font = F.medium,
        anchor = "top-left", layer = 32,
    })
    draw.text(fittedText(state.aux_debug_cursor, panelW - 24 * scale, fontSize("small")), {
        x = x + 12 * scale, y = y + 36 * scale,
        size = fontSize("small"), color = C.muted, font = F.regular,
        anchor = "top-left", layer = 32,
    })
    if state.aux_debug_empty == true then
        draw.text("<no future auxiliary events>", {
            x = x + 12 * scale, y = y + 64 * scale,
            size = fontSize("small"), color = C.muted, font = F.regular,
            anchor = "top-left", layer = 32,
        })
    else
        for i, item in ipairs(lines) do
            draw.text(fittedText(item.label, panelW - 24 * scale, fontSize("small")), {
                x = x + 12 * scale, y = y + (64 + (i - 1) * 28) * scale,
                size = fontSize("small"), color = item.active and C.text or C.muted,
                font = F.regular, anchor = "top-left", layer = 32,
            })
        end
    end
end

local function drawExportPopup(state, w, h, layer)
    if state.meta_export_expanded ~= true then return end
    local scale = ACTIVE_SCALE
    local options = state.meta_export_options or {}
    if #options == 0 then return end
    local margin = 16 * scale
    local sidePadding = 18 * scale
    local rowGap = 6 * scale
    local headerArea = 112 * scale
    local bottomPadding = 18 * scale
    local panelW = math.min(760 * scale, math.max(1, w - margin * 2))
    local optionW = math.max(1, panelW - sidePadding * 2)
    local textWidth = math.max(1, optionW - 32 * scale)
    local titleSize = fontSize("body")
    local descSize = fontSize("small")
    local titleLineH = titleSize * 1.18
    local descLineH = descSize * 1.28
    local titleTop = 10 * scale
    local descGap = 4 * scale
    local rowBottom = 10 * scale
    local rows = {}
    local rowsHeight = 0

    for i, item in ipairs(options) do
        local lines = wrapMeasuredText(item.description or "", textWidth, descSize, F.regular)
        local rowH = titleTop + titleLineH + descGap + #lines * descLineH + rowBottom
        rows[i] = { item = item, lines = lines, height = rowH }
        rowsHeight = rowsHeight + rowH
    end

    local requestedH = headerArea + rowsHeight + rowGap * math.max(0, #rows - 1) + bottomPadding
    local panelH = math.min(requestedH, math.max(1, h - margin * 2))
    local x = (w - panelW) * 0.5
    local y = (h - panelH) * 0.5
    local contentTop = y + headerArea
    local baseLayer = layer or 150

    -- Register a full-screen hit target first so clicks outside an option close the popup.
    ui.button({ id = "editor_export_backdrop", x = 0, y = 0, width = w, height = h,
        action = "editor.meta.export_close", hit_test_priority = 90 })
    draw.rect({ x = 0, y = 0, width = w, height = h,
        color = { r = 0, g = 0, b = 0, a = 190 }, layer = baseLayer })
    UI.draw_panel({ id = "editor_export_panel", x = x, y = y, width = panelW, height = panelH,
        color = C.panel, alpha = 0.99, layer = baseLayer + 1 })
    draw.rect({ parent = "editor_export_panel", x = 0, y = 0, width = panelW, height = 4 * scale,
        color = C.accent, layer = baseLayer + 2 })
    draw.text("EXPORT CHART", { parent = "editor_export_panel", x = panelW * 0.5,
        y = 32 * scale, size = fontSize("heading"), color = C.text, font = F.medium,
        anchor = "center", layer = baseLayer + 3 })
    draw.text("Choose a format for this chart or song bundle.", { parent = "editor_export_panel",
        x = panelW * 0.5, y = 68 * scale, size = fontSize("small"), color = C.muted,
        font = F.regular, anchor = "center", layer = baseLayer + 3 })

    local rowY = contentTop
    for _, row in ipairs(rows) do
        local item = row.item
        local rowH = row.height
        UI.draw_button({ id = item.id, x = x + sidePadding, y = rowY,
            width = optionW, height = rowH, label = "", action = item.action, value = item.value,
            selected = item.selected == true, variant = item.variant or "secondary", accent = true,
            font = F.medium, text_size = titleSize, hit_test_priority = 110,
            layer = baseLayer + 4 })
        draw.text(item.label or "", {
            parent = item.id .. "_frame", x = 16 * scale, y = titleTop,
            size = titleSize, color = C.text, font = F.medium,
            anchor = "top-left", layer = baseLayer + 6,
        })
        for lineIndex, line in ipairs(row.lines) do
            draw.text(line, {
                parent = item.id .. "_frame", x = 16 * scale,
                y = titleTop + titleLineH + descGap + (lineIndex - 1) * descLineH,
                size = descSize, color = C.muted, font = F.regular,
                anchor = "top-left", layer = baseLayer + 6,
            })
        end
        rowY = rowY + rowH + rowGap
    end
end

local function drawVisualizerSettings(state, w, h, layer)
    if state.visualizer_settings_open ~= true then return end

    local scale = ACTIVE_SCALE
    local base = layer or 210
    local panelW = math.min(1060 * scale, w - 40 * scale)
    local panelH = math.min(860 * scale, h - 40 * scale)
    panelW = math.max(1, panelW)
    panelH = math.max(1, panelH)
    local x = (w - panelW) * 0.5
    local y = (h - panelH) * 0.5
    local padding = 28 * scale
    local hasBackgroundVideo = state.visualizer_background_video_available == true
    local fitBackgroundVideo = state.visualizer_fit_background_video == true
    local previewVerticalReserve = hasBackgroundVideo and 370 * scale or 176 * scale
    local previewSize = math.max(1, math.min(360 * scale,
        panelH - previewVerticalReserve, panelW * 0.36))
    local previewX = x + padding
    local previewY = y + 88 * scale
    local controlsX = previewX + previewSize + 34 * scale
    local controlsW = math.max(1, x + panelW - padding - controlsX)
    local controlTop = y + 82 * scale
    -- Video-only controls are placed after IMAGE PULSE. Scale their row pitch
    -- to the available modal height so the added fit/dimmer controls never
    -- collide with the FFT, blend, color, or footer sections.
    local videoControlRows = hasBackgroundVideo and (fitBackgroundVideo and 5 or 4) or 0
    local settingsRowCountForLayout = 6 + videoControlRows
    local rowHeight = hasBackgroundVideo
        and math.max(34 * scale, math.min(44 * scale,
            (panelH - 300 * scale) / math.max(1, settingsRowCountForLayout)))
        or 66 * scale

    -- A high-priority full-screen shield keeps clicks away from the chart and
    -- metadata controls. The modal's own controls are registered above it.
    ui.button({ id = "editor_visualizer_modal_backdrop", x = 0, y = 0, width = w, height = h,
        action = "editor.visualizer.block" })
    draw.rect({ x = 0, y = 0, width = w, height = h,
        color = { r = 0, g = 0, b = 0, a = 205 }, layer = base })
    UI.draw_panel({ id = "editor_visualizer_panel", x = x, y = y,
        width = panelW, height = panelH, color = C.panel, alpha = 0.99, layer = base + 1 })
    draw.rect({ x = x, y = y, width = panelW, height = 3 * scale,
        color = C.accent, layer = base + 2 })
    draw.text("PREVIEW VIDEO VISUALIZER", {
        x = x + padding, y = y + 25 * scale, size = fontSize("heading"),
        color = C.text, font = F.medium, anchor = "top-left", layer = base + 3,
    })
    draw.text("Changes update the preview immediately and are used by EXPORT VIDEO.", {
        x = x + padding, y = y + 54 * scale, size = fontSize("small"),
        color = C.muted, font = F.regular, anchor = "top-left", layer = base + 3,
    })

    -- C# supplies the current chart-time-synchronized background video and
    -- current FFT bands; Lua composes the video, optional first-frame artwork,
    -- bars, and all preview UI into the same square frame as the export.
    draw.rect({ x = previewX, y = previewY, width = previewSize, height = previewSize,
        color = { r = 0, g = 0, b = 0, a = 255 }, layer = base + 3 })
    local previewClip = { left = previewX, top = previewY,
        right = previewX + previewSize, bottom = previewY + previewSize }
    local useBackgroundVideo = state.visualizer_use_background_video == true
        and state.visualizer_background_video_available == true
    local fitVideoToFrame = useBackgroundVideo and fitBackgroundVideo
    local backgroundVideo = useBackgroundVideo and game.background_video or nil
    local artwork = game.album
    local showAlbum = not useBackgroundVideo or state.visualizer_show_album_image_on_first_frame ~= false
    local imagePulseScale = math.max(1, num(state.visualizer_preview_image_scale, 1))

    -- In fit mode the pulsing album artwork fills the square behind the video.
    -- The dimmer is applied between the artwork and the fitted video itself.
    if fitVideoToFrame and artwork ~= nil then
        local sourceW = math.max(1, num(artwork.width, previewSize))
        local sourceH = math.max(1, num(artwork.height, previewSize))
        local fill = math.max(previewSize / sourceW, previewSize / sourceH) * imagePulseScale
        local imageW = sourceW * fill
        local imageH = sourceH * fill
        draw.sprite(artwork, {
            x = previewX + (previewSize - imageW) * 0.5,
            y = previewY + (previewSize - imageH) * 0.5,
            width = imageW, height = imageH, alpha = 1.0, clip = previewClip,
            anchor = "top-left", layer = base + 4,
        })
        local dimmerAlpha = clamp(num(state.visualizer_background_dimmer, 50), 0, 100) / 100
        if dimmerAlpha > 0.001 then
            draw.rect({ x = previewX, y = previewY, width = previewSize, height = previewSize,
                color = { r = 0, g = 0, b = 0, a = math.floor(dimmerAlpha * 255 + 0.5) },
                layer = base + 5 })
        end
    end

    if backgroundVideo ~= nil then
        local sourceW = math.max(1, num(backgroundVideo.width, previewSize))
        local sourceH = math.max(1, num(backgroundVideo.height, previewSize))
        local scaleVideo = fitVideoToFrame
            and math.min(previewSize / sourceW, previewSize / sourceH)
            or math.max(previewSize / sourceW, previewSize / sourceH)
        local videoW = sourceW * scaleVideo
        local videoH = sourceH * scaleVideo
        draw.sprite(backgroundVideo, {
            x = previewX + (previewSize - videoW) * 0.5,
            y = previewY + (previewSize - videoH) * 0.5,
            width = videoW, height = videoH, alpha = 1.0, clip = previewClip,
            anchor = "top-left", layer = base + 6,
        })
    end

    if artwork ~= nil and showAlbum then
        local sourceW = math.max(1, num(artwork.width, previewSize))
        local sourceH = math.max(1, num(artwork.height, previewSize))
        local fit = math.min(previewSize / sourceW, previewSize / sourceH)
        local imageW = sourceW * fit * imagePulseScale
        local imageH = sourceH * fit * imagePulseScale
        local imageAlpha = 1.0
        if useBackgroundVideo then
            local fadeSeconds = clamp(num(state.visualizer_album_image_fade_time_ms, 1500), 100, 10000) / 1000
            local elapsed = math.max(0, num(state.visualizer_preview_video_clip_elapsed, 0))
            imageAlpha = clamp(1 - elapsed / fadeSeconds, 0, 1)
        end
        if imageAlpha > 0.001 then
            draw.sprite(artwork, {
                x = previewX + (previewSize - imageW) * 0.5,
                y = previewY + (previewSize - imageH) * 0.5,
                width = imageW, height = imageH, alpha = imageAlpha, clip = previewClip,
                anchor = "top-left", layer = base + 7,
            })
        end
    elseif not useBackgroundVideo and artwork == nil then
        draw.text("NO ALBUM ART", { x = previewX + previewSize * 0.5,
            y = previewY + previewSize * 0.5, size = fontSize("body"),
            color = C.muted, font = F.medium, anchor = "center", layer = base + 7 })
    end
    local bands = state.visualizer_preview_bands or {}
    local count = math.min(#bands, math.max(0, num(state.visualizer_bar_count, 45)))
    local previewColor = state.visualizer_preview_color or { r = 248, g = 113, b = 113, a = 255 }
    if state.visualizer_preview_ready == true and count > 0 then
        local cellWidth = previewSize / count
        local gapPx = previewSize * (num(state.visualizer_gap, 2) / 720)
        local barHeightScale = num(state.visualizer_height, 180) / 720 * previewSize
        local opacity = clamp(num(state.visualizer_opacity, 60) / 100, 0, 1)
        local blendMode = tostring(state.visualizer_blend_mode or "normal")
        local additive = blendMode == "additive"
        -- Normal uses straight-alpha blending. Additive uses premultiplied RGB
        -- because the GPU additive state sums source RGB directly. Multiply is
        -- handled by the chart-editor rect renderer with the same opacity math
        -- as the exported-video filter.
        local colorScale = additive and opacity or 1
        local barColor = {
            r = clamp(num(previewColor.r, 248), 0, 255) * colorScale,
            g = clamp(num(previewColor.g, 113), 0, 255) * colorScale,
            b = clamp(num(previewColor.b, 113), 0, 255) * colorScale,
            a = math.floor(opacity * 255 + 0.5),
        }
        local barBlend = blendMode == "additive" and "add"
            or (blendMode == "multiply" and "multiply" or nil)
        for index = 1, count do
            local barHeight = clamp(num(bands[index], 0) * barHeightScale, 0, previewSize)
            if barHeight > 0 then
                local barX = previewX + (index - 1) * cellWidth
                local nextX = previewX + index * cellWidth
                local barW = math.max(1, nextX - barX - gapPx)
                draw.rect({ x = barX, y = previewY + previewSize - barHeight,
                    width = barW, height = barHeight, color = barColor,
                    blend = barBlend, layer = base + 8 })
            end
        end
    else
        draw.text("IMPORT SONG AUDIO TO PREVIEW", {
            x = previewX + previewSize * 0.5, y = previewY + previewSize * 0.5,
            size = fontSize("small"), color = C.muted, font = F.regular,
            anchor = "center", layer = base + 9,
        })
    end
    UI.draw_button({ id = "editor_visualizer_modal_play_audio", x = previewX,
        y = previewY + previewSize + 16 * scale, width = previewSize, height = 40 * scale,
        label = state.visualizer_preview_playing == true and "STOP AUDIO" or "PLAY AUDIO",
        action = "editor.visualizer.play", enabled = state.visualizer_preview_ready == true,
        variant = state.visualizer_preview_playing == true and "primary" or "secondary",
        font = F.medium, text_size = fontSize("small"), hit_test_priority = 700,
        layer = base + 10 })
    draw.text(state.visualizer_preview_playing == true
            and ("LIVE  ·  " .. tostring(state.visualizer_preview_time or ""))
            or ("SAMPLE  ·  " .. tostring(state.visualizer_preview_time or "")), {
        x = previewX, y = previewY + previewSize + 62 * scale,
        size = fontSize("small"), color = C.muted, font = F.regular,
        anchor = "top-left", layer = base + 10,
    })


    local function drawVisualizerSlider(id, caption, value, minimum, maximum, suffix, index, step)
        local rowY = controlTop + index * rowHeight
        local editing = tostring(state.visualizer_editing_field or "") == id
        local fieldText = editing and tostring(state.visualizer_editing_text or "")
            or (tostring(math.floor(num(value, minimum) + 0.5)) .. suffix)
        label(caption, controlsX, rowY, fontSize("small"), C.muted, nil, base + 4, F.medium)

        local fieldW = math.min(160 * scale, math.max(112 * scale, controlsW * 0.28))
        local fieldGap = 12 * scale
        local trackW = math.max(1, controlsW - fieldW - fieldGap)
        local fieldX = controlsX + controlsW - fieldW
        local fieldY = rowY + (hasBackgroundVideo and 6 or 9) * scale
        local fieldH = (hasBackgroundVideo and 30 or 34) * scale
        UI.draw_input({
            id = "editor_visualizer_modal_" .. id .. "_value",
            x = fieldX, y = fieldY, width = fieldW, height = fieldH,
            label = "", text_size = fontSize("small"), text_color = C.text,
            font = F.medium, background_color = editing and C.selected or C.button,
            selected = editing, action = "editor.visualizer.edit_value", value = id,
            hit_test_priority = 820, layer = base + 7,
        })

        local textSize = fontSize("small")
        local selectionStart = clamp(num(state.visualizer_editing_selection_start, 0), 0, #fieldText)
        local selectionEnd = clamp(num(state.visualizer_editing_selection_end, selectionStart), selectionStart, #fieldText)
        local caret = clamp(num(state.visualizer_editing_caret, #fieldText), 0, #fieldText)
        local textMeasureOptions = { font = F.medium, size = textSize }
        local function measureVisualizerPrefix(byteIndex)
            byteIndex = clamp(num(byteIndex, 0), 0, #fieldText)
            return draw.measure_text(string.sub(fieldText, 1, byteIndex), textMeasureOptions)
        end
        local caretByteIndex = clamp(num(state.visualizer_editing_caret_byte_index, caret), 0, #fieldText)
        local selectionStartByteIndex = clamp(num(state.visualizer_editing_selection_start_byte_index, selectionStart), 0, #fieldText)
        local selectionEndByteIndex = clamp(num(state.visualizer_editing_selection_end_byte_index, selectionEnd), 0, #fieldText)
        local textWidth = draw.measure_text(fieldText, textMeasureOptions)
        local caretOffset = measureVisualizerPrefix(caretByteIndex)
        local selectionOffset = measureVisualizerPrefix(selectionStartByteIndex)
        local selectionWidth = math.max(0,
            measureVisualizerPrefix(selectionEndByteIndex) - selectionOffset)
        textWidth = math.min(math.max(1, fieldW - 14 * scale), textWidth)
        caretOffset = clamp(caretOffset, 0, textWidth)
        selectionOffset = clamp(selectionOffset, 0, textWidth)
        selectionWidth = math.min(math.max(0, textWidth - selectionOffset), math.max(0, selectionWidth))
        local textLeft = fieldX + (fieldW - textWidth) * 0.5
        if editing and selectionEnd > selectionStart and selectionWidth > 0 then
            draw.rect({ x = textLeft + selectionOffset, y = fieldY + 5 * scale,
                width = math.max(1, selectionWidth), height = fieldH - 10 * scale,
                color = C.accent_dim, layer = base + 8 })
        end
        draw.text(fieldText, { x = fieldX + fieldW * 0.5, y = fieldY + fieldH * 0.5,
            size = textSize, color = editing and C.text or C.muted, font = F.medium,
            anchor = "center", layer = base + 9 })
        if editing then
            local caretX = math.min(fieldX + fieldW - 7 * scale, textLeft + caretOffset)
            draw.rect({ x = caretX, y = fieldY + 7 * scale, width = 2 * scale,
                height = fieldH - 14 * scale, color = C.text, layer = base + 10 })
        end

        local trackX = controlsX
        local trackY = rowY + (hasBackgroundVideo and 28 or 30) * scale
        local trackH = 7 * scale
        local ratio = clamp((num(value, minimum) - minimum) / math.max(1, maximum - minimum), 0, 1)
        draw.rect({ x = trackX, y = trackY, width = trackW, height = trackH,
            color = C.hover, layer = base + 5 })
        if ratio > 0 then
            draw.rect({ x = trackX, y = trackY, width = trackW * ratio, height = trackH,
                color = C.accent, layer = base + 6 })
        end
        local thumbW = 14 * scale
        local thumbX = clamp(trackX + trackW * ratio - thumbW * 0.5,
            trackX, trackX + trackW - thumbW)
        local thumbTop = trackY - (hasBackgroundVideo and 5 or 7) * scale
        draw.rect({ x = thumbX, y = thumbTop, width = thumbW,
            height = (hasBackgroundVideo and 17 or 21) * scale, color = C.text, layer = base + 7 })
        ui.slider({ id = "editor_visualizer_modal_" .. id .. "_slider", x = trackX, y = rowY + (hasBackgroundVideo and 17 or 20) * scale,
            width = trackW, height = (hasBackgroundVideo and 26 or 28) * scale,
            min = minimum, max = maximum, value = num(value, minimum), step = step or 1,
            action = "editor.visualizer." .. id .. ".change",
            release_action = "editor.visualizer.save" })
    end

    local function drawVisualizerToggle(id, caption, enabled, index)
        local rowY = controlTop + index * rowHeight
        -- Keep the caption in the same left-side label area as the slider rows,
        -- leaving the numeric-value column clear for the ON/OFF field.
        local fieldW = math.min(160 * scale, math.max(112 * scale, controlsW * 0.28))
        local fieldGap = 12 * scale
        local fieldX = controlsX + controlsW - fieldW
        local captionClip = {
            left = controlsX, top = rowY,
            right = math.max(controlsX + 1, fieldX - fieldGap),
            bottom = rowY + rowHeight - 2 * scale,
        }
        -- Unlike slider captions, this row has no track beneath it. Center its
        -- label against the ON/OFF field rather than using the slider caption's
        -- top-aligned position.
        local fieldY = rowY + (hasBackgroundVideo and 6 or 9) * scale
        local fieldH = (hasBackgroundVideo and 30 or 34) * scale
        local captionSize = fontSize("small")
        local captionY = fieldY + math.max(0, (fieldH - captionSize) * 0.5)
        label(caption, controlsX, captionY, captionSize, C.muted, nil,
            base + 4, F.medium, captionClip)

        -- Use the same flat field treatment as the slider's numeric input. The
        -- slider track is omitted and its value field becomes an ON/OFF button.
        UI.draw_button({
            id = "editor_visualizer_modal_" .. id,
            x = fieldX, y = fieldY, width = fieldW, height = fieldH,
            label = enabled and "ON" or "OFF",
            action = "editor.visualizer." .. id,
            value = not enabled,
            background_color = enabled and C.selected or C.button,
            text_color = C.text,
            accent = false,
            variant = "secondary",
            font = F.medium, text_size = fontSize("small"),
            hit_test_priority = 820, layer = base + 8,
        })
    end

    drawVisualizerSlider("gain", "GAIN", state.visualizer_gain, 1, 48, "x", 0)
    drawVisualizerSlider("bars", "BAR COUNT", state.visualizer_bar_count, 15, 90, "", 1)
    drawVisualizerSlider("height", "HEIGHT", state.visualizer_height, 60, 240, " px", 2)
    drawVisualizerSlider("opacity", "OPACITY", state.visualizer_opacity, 0, 100, "%", 3)
    drawVisualizerSlider("gap", "BAR GAP", state.visualizer_gap, 0, 6, " px", 4)
    drawVisualizerSlider("image_pulse", "IMAGE PULSE", state.visualizer_image_pulse, 0, 100, "%", 5)

    local settingsRowCount = 6
    if hasBackgroundVideo then
        drawVisualizerToggle("use_background_video", "USE BACKGROUND VIDEO",
            state.visualizer_use_background_video == true, 6)
        drawVisualizerToggle("show_album_image_on_first_frame", "SHOW ALBUM IMAGE ON FIRST FRAME",
            state.visualizer_show_album_image_on_first_frame ~= false, 7)
        drawVisualizerSlider("album_fade", "ALBUM IMAGE FADE TIME",
            state.visualizer_album_image_fade_time_ms, 100, 10000, " ms", 8, 100)
        drawVisualizerToggle("fit_background_video", "FIT VIDEO TO FRAME",
            state.visualizer_fit_background_video == true, 9)
        settingsRowCount = 10
        if state.visualizer_fit_background_video == true then
            drawVisualizerSlider("background_dimmer", "BACKGROUND DIMMER",
                state.visualizer_background_dimmer, 0, 100, "%", 10, 5)
            settingsRowCount = 11
        end
    end

    local fftY = controlTop + settingsRowCount * rowHeight + 2 * scale
    label("FFT WINDOW", controlsX, fftY, fontSize("small"), C.muted, nil, base + 4, F.medium)
    local fftGap = 8 * scale
    local fftW = math.max(1, (controlsW - fftGap * 2) / 3)
    for index, fft in ipairs({ 1024, 2048, 4096 }) do
        local selected = num(state.visualizer_fft_size, 2048) == fft
        UI.draw_button({ id = "editor_visualizer_modal_fft_" .. tostring(fft),
            x = controlsX + (index - 1) * (fftW + fftGap), y = fftY + 25 * scale,
            width = fftW, height = 34 * scale, label = tostring(fft),
            action = "editor.visualizer.fft", value = fft, selected = selected,
            variant = selected and "primary" or "secondary", font = F.medium,
            text_size = fontSize("small"), hit_test_priority = 700, layer = base + 8 })
    end

    local blendY = fftY + (hasBackgroundVideo and 58 or 66) * scale
    label("BAR BLENDING", controlsX, blendY, fontSize("small"), C.muted, nil, base + 4, F.medium)
    local blendModes = {
        { id = "normal", label = "NORMAL" },
        { id = "additive", label = "ADDITIVE" },
        { id = "multiply", label = "MULTIPLY" },
    }
    local blendGap = 8 * scale
    local blendButtonW = math.max(1, (controlsW - blendGap * 2) / 3)
    for index, option in ipairs(blendModes) do
        local selected = tostring(state.visualizer_blend_mode or "normal") == option.id
        UI.draw_button({ id = "editor_visualizer_modal_blend_" .. option.id,
            x = controlsX + (index - 1) * (blendButtonW + blendGap),
            y = blendY + 22 * scale, width = blendButtonW, height = 32 * scale,
            label = option.label, action = "editor.visualizer.blend_mode", value = option.id,
            selected = selected, variant = selected and "primary" or "secondary",
            font = F.medium, text_size = fontSize("small"),
            hit_test_priority = 700, layer = base + 8 })
    end

    -- BAR BLENDING buttons occupy blendY + 22 .. blendY + 54.
    -- Keep BAR COLOR below that row in both layouts; the old video-specific
    -- +46 offset put the label underneath the buttons' higher draw layer.
    label("BAR COLOR", controlsX, blendY + 58 * scale, fontSize("small"), C.muted, nil, base + 4, F.medium)
    local colorOptions = state.visualizer_color_options or {}
    local currentColor = tostring(state.visualizer_color or "#F87171")
    local swatchSize = 26 * scale
    local swatchGap = 10 * scale
    local swatchY = blendY + 80 * scale
    for index, option in ipairs(colorOptions) do
        local swatchX = controlsX + (index - 1) * (swatchSize + swatchGap)
        local selected = currentColor == tostring(option.id)
        local color = { r = num(option.r, 248), g = num(option.g, 113),
            b = num(option.b, 113), a = 255 }
        ui.button({ id = "editor_visualizer_modal_color_" .. tostring(index),
            x = swatchX - 2 * scale, y = swatchY - 2 * scale,
            width = swatchSize + 4 * scale, height = swatchSize + 4 * scale,
            action = "editor.visualizer.color", value = option.id,
            selected = selected, hit_test_priority = 720, layer = base + 9 })
        draw.rect({ x = swatchX - 2 * scale, y = swatchY - 2 * scale,
            width = swatchSize + 4 * scale, height = swatchSize + 4 * scale,
            color = selected and C.accent or C.accent_dim, layer = base + 9 })
        draw.rect({ x = swatchX, y = swatchY, width = swatchSize, height = swatchSize,
            color = color, layer = base + 10 })
    end

    local footerY = y + panelH - 54 * scale
    local buttonW = 116 * scale
    local buttonH = 36 * scale
    UI.draw_button({ id = "editor_visualizer_modal_export", x = x + padding,
        y = footerY, width = 154 * scale, height = buttonH, label = "EXPORT VIDEO",
        action = "editor.visualizer.export", enabled = state.visualizer_export_enabled == true,
        variant = "secondary", accent = true, font = F.medium,
        text_size = fontSize("small"), hit_test_priority = 700, layer = base + 8 })
    UI.draw_button({ id = "editor_visualizer_modal_reset", x = x + panelW - padding - buttonW * 2 - 10 * scale,
        y = footerY, width = buttonW, height = buttonH, label = "RESET",
        action = "editor.visualizer.reset", variant = "secondary", font = F.medium,
        text_size = fontSize("small"), hit_test_priority = 700, layer = base + 8 })
    UI.draw_button({ id = "editor_visualizer_modal_close", x = x + panelW - padding - buttonW,
        y = footerY, width = buttonW, height = buttonH, label = "CLOSE",
        action = "editor.visualizer.close", variant = "primary", font = F.medium,
        text_size = fontSize("small"), hit_test_priority = 700, layer = base + 8 })
end

local function drawBackgroundVideoImportSettings(state, w, h, layer)
    if state.background_video_import_settings_open ~= true then return end

    local scale = ACTIVE_SCALE
    local base = layer or 230
    local panelW = math.max(1, math.min(760 * scale, w - 40 * scale))
    local panelH = math.max(1, math.min(540 * scale, h - 40 * scale))
    local x = (w - panelW) * 0.5
    local y = (h - panelH) * 0.5
    local padding = 28 * scale
    local quality = clamp(num(state.background_video_import_quality, 65), 0, 100)
    local outputFormat = tostring(state.background_video_import_format or "webm"):lower() == "mp4" and "mp4" or "webm"
    local sourceFpsText = tostring(state.background_video_import_source_fps or "Unknown")
    local outputFpsText = tostring(state.background_video_import_output_fps or "60")
    local maxOutputFpsText = tostring(state.background_video_import_max_fps or "60")
    local sourceResolutionText = tostring(state.background_video_import_source_resolution or "Unknown")
    local outputHeightText = tostring(state.background_video_import_output_height or "1080")
    local maxOutputHeightText = tostring(state.background_video_import_max_height or "1080")
    local fpsEditing = tostring(state.visualizer_editing_field or "") == "background_video_fps"
    local fpsFieldText = fpsEditing and tostring(state.visualizer_editing_text or "") or outputFpsText
    local heightEditing = tostring(state.visualizer_editing_field or "") == "background_video_height"
    local heightFieldText = heightEditing and tostring(state.visualizer_editing_text or "") or outputHeightText

    -- Match the preview visualizer modal: a dimming shield, accented panel,
    -- clearly separated settings area, and a fixed footer for the final action.
    ui.button({ id = "editor_background_video_import_backdrop", x = 0, y = 0,
        width = w, height = h, action = "editor.background_video_import.block" })
    draw.rect({ x = 0, y = 0, width = w, height = h,
        color = { r = 0, g = 0, b = 0, a = 205 }, layer = base })
    UI.draw_panel({ id = "editor_background_video_import_panel", x = x, y = y,
        width = panelW, height = panelH, color = C.panel, alpha = 0.99, layer = base + 1 })
    draw.rect({ x = x, y = y, width = panelW, height = 3 * scale,
        color = C.accent, layer = base + 2 })

    draw.text("IMPORT BACKGROUND VIDEO", {
        x = x + padding, y = y + 25 * scale, size = fontSize("heading"),
        color = C.text, font = F.medium, anchor = "top-left", layer = base + 3,
    })
    draw.text("Choose the output format, frame rate, output height and quality.", {
        x = x + padding, y = y + 56 * scale, size = fontSize("small"),
        color = C.muted, font = F.regular, anchor = "top-left", layer = base + 3,
    })

    local infoY = y + 112 * scale
    draw.rect({ x = x + padding, y = infoY, width = panelW - padding * 2,
        height = 78 * scale, color = C.button, layer = base + 4 })
    local formatButtonW = 72 * scale
    local formatButtonH = 28 * scale
    local formatGap = 7 * scale
    local formatX = x + panelW - padding - formatButtonW * 2 - formatGap
    draw.text("OUTPUT FORMAT", {
        x = formatX, y = infoY + 8 * scale, size = fontSize("small"),
        color = C.muted, font = F.medium, anchor = "top-left", layer = base + 5,
    })
    UI.draw_button({ id = "editor_background_video_import_format_webm",
        x = formatX, y = infoY + 34 * scale, width = formatButtonW, height = formatButtonH,
        label = "WEBM", action = "editor.background_video_import.format", value = "webm",
        selected = outputFormat == "webm", variant = outputFormat == "webm" and "primary" or "secondary",
        font = F.medium, text_size = fontSize("small"), hit_test_priority = 770, layer = base + 7 })
    UI.draw_button({ id = "editor_background_video_import_format_mp4",
        x = formatX + formatButtonW + formatGap, y = infoY + 34 * scale,
        width = formatButtonW, height = formatButtonH, label = "MP4",
        action = "editor.background_video_import.format", value = "mp4",
        selected = outputFormat == "mp4", variant = outputFormat == "mp4" and "primary" or "secondary",
        font = F.medium, text_size = fontSize("small"), hit_test_priority = 770, layer = base + 7 })
    draw.text(fittedMeasuredText(tostring(state.background_video_import_file_name or "Selected video"),
            formatX - x - padding - 28 * scale, fontSize("body"), F.medium), {
        x = x + padding + 14 * scale, y = infoY + 14 * scale,
        size = fontSize("body"), color = C.text, font = F.medium,
        anchor = "top-left", layer = base + 5,
    })
    draw.text((outputFormat == "mp4" and "H.264 / MP4" or "VP9 / WEBM") ..
            "  ·  " .. outputFpsText .. " FPS  ·  " .. outputHeightText .. "p MAX  ·  AUDIO REMOVED", {
        x = x + padding + 14 * scale, y = infoY + 48 * scale,
        size = fontSize("small"), color = C.muted, font = F.regular,
        anchor = "top-left", layer = base + 5,
    })

    local fpsY = infoY + 96 * scale
    label("OUTPUT FRAME RATE", x + padding, fpsY, fontSize("small"), C.muted,
        nil, base + 4, F.medium)
    draw.text("SOURCE: " .. sourceFpsText .. " FPS  ·  OUTPUT RANGE: 1–" .. maxOutputFpsText .. " FPS", {
        x = x + padding, y = fpsY + 24 * scale, size = fontSize("small"),
        color = C.muted, font = F.regular, anchor = "top-left", layer = base + 5,
    })

    local fpsFieldW = 124 * scale
    local fpsFieldH = 30 * scale
    local fpsFieldX = x + panelW - padding - fpsFieldW
    local fpsFieldY = fpsY - 5 * scale
    UI.draw_input({
        id = "editor_background_video_import_fps_value",
        x = fpsFieldX, y = fpsFieldY, width = fpsFieldW, height = fpsFieldH,
        label = "", text_size = fontSize("small"), text_color = C.text,
        font = F.medium, background_color = fpsEditing and C.selected or C.button,
        selected = fpsEditing, action = "editor.background_video_import.fps.edit",
        value = "background_video_fps", hit_test_priority = 825, layer = base + 7,
    })
    local fpsTextMeasure = draw.measure_text(fpsFieldText, { font = F.medium, size = fontSize("small") })
    local fpsTextWidth = math.min(math.max(1, fpsFieldW - 14 * scale), fpsTextMeasure)
    local fpsTextLeft = fpsFieldX + (fpsFieldW - fpsTextWidth) * 0.5
    local fpsSelectionStart = clamp(num(state.visualizer_editing_selection_start, 0), 0, #fpsFieldText)
    local fpsSelectionEnd = clamp(num(state.visualizer_editing_selection_end, fpsSelectionStart), fpsSelectionStart, #fpsFieldText)
    local fpsCaret = clamp(num(state.visualizer_editing_caret, #fpsFieldText), 0, #fpsFieldText)
    local fpsCaretOffset = draw.measure_text(string.sub(fpsFieldText, 1,
        clamp(num(state.visualizer_editing_caret_byte_index, fpsCaret), 0, #fpsFieldText)),
        { font = F.medium, size = fontSize("small") })
    local fpsSelectionStartOffset = draw.measure_text(string.sub(fpsFieldText, 1,
        clamp(num(state.visualizer_editing_selection_start_byte_index, fpsSelectionStart), 0, #fpsFieldText)),
        { font = F.medium, size = fontSize("small") })
    local fpsSelectionEndOffset = draw.measure_text(string.sub(fpsFieldText, 1,
        clamp(num(state.visualizer_editing_selection_end_byte_index, fpsSelectionEnd), 0, #fpsFieldText)),
        { font = F.medium, size = fontSize("small") })
    if fpsEditing and fpsSelectionEnd > fpsSelectionStart and fpsSelectionEndOffset > fpsSelectionStartOffset then
        draw.rect({ x = fpsTextLeft + fpsSelectionStartOffset, y = fpsFieldY + 5 * scale,
            width = fpsSelectionEndOffset - fpsSelectionStartOffset, height = fpsFieldH - 10 * scale,
            color = C.accent_dim, layer = base + 8 })
    end
    draw.text(fpsFieldText, { x = fpsFieldX + fpsFieldW * 0.5, y = fpsFieldY + fpsFieldH * 0.5,
        size = fontSize("small"), color = fpsEditing and C.text or C.muted, font = F.medium,
        anchor = "center", layer = base + 9 })
    if fpsEditing then
        local caretX = math.min(fpsFieldX + fpsFieldW - 7 * scale, fpsTextLeft + fpsCaretOffset)
        draw.rect({ x = caretX, y = fpsFieldY + 7 * scale, width = 2 * scale,
            height = fpsFieldH - 14 * scale, color = C.text, layer = base + 10 })
    end

    local heightY = fpsY + 68 * scale
    label("OUTPUT HEIGHT", x + padding, heightY, fontSize("small"), C.muted,
        nil, base + 4, F.medium)
    draw.text("SOURCE: " .. sourceResolutionText .. "  ·  MAX OUTPUT HEIGHT: " .. maxOutputHeightText .. " px", {
        x = x + padding, y = heightY + 24 * scale, size = fontSize("small"),
        color = C.muted, font = F.regular, anchor = "top-left", layer = base + 5,
    })

    local heightFieldW = 124 * scale
    local heightFieldH = 30 * scale
    local heightFieldX = x + panelW - padding - heightFieldW
    local heightFieldY = heightY - 5 * scale
    UI.draw_input({
        id = "editor_background_video_import_height_value",
        x = heightFieldX, y = heightFieldY, width = heightFieldW, height = heightFieldH,
        label = "", text_size = fontSize("small"), text_color = C.text,
        font = F.medium, background_color = heightEditing and C.selected or C.button,
        selected = heightEditing, action = "editor.background_video_import.height.edit",
        value = "background_video_height", hit_test_priority = 826, layer = base + 7,
    })
    local heightTextMeasure = draw.measure_text(heightFieldText, { font = F.medium, size = fontSize("small") })
    local heightTextWidth = math.min(math.max(1, heightFieldW - 14 * scale), heightTextMeasure)
    local heightTextLeft = heightFieldX + (heightFieldW - heightTextWidth) * 0.5
    local heightSelectionStart = clamp(num(state.visualizer_editing_selection_start, 0), 0, #heightFieldText)
    local heightSelectionEnd = clamp(num(state.visualizer_editing_selection_end, heightSelectionStart), heightSelectionStart, #heightFieldText)
    local heightCaret = clamp(num(state.visualizer_editing_caret, #heightFieldText), 0, #heightFieldText)
    local heightCaretOffset = draw.measure_text(string.sub(heightFieldText, 1,
        clamp(num(state.visualizer_editing_caret_byte_index, heightCaret), 0, #heightFieldText)),
        { font = F.medium, size = fontSize("small") })
    local heightSelectionStartOffset = draw.measure_text(string.sub(heightFieldText, 1,
        clamp(num(state.visualizer_editing_selection_start_byte_index, heightSelectionStart), 0, #heightFieldText)),
        { font = F.medium, size = fontSize("small") })
    local heightSelectionEndOffset = draw.measure_text(string.sub(heightFieldText, 1,
        clamp(num(state.visualizer_editing_selection_end_byte_index, heightSelectionEnd), 0, #heightFieldText)),
        { font = F.medium, size = fontSize("small") })
    if heightEditing and heightSelectionEnd > heightSelectionStart and heightSelectionEndOffset > heightSelectionStartOffset then
        draw.rect({ x = heightTextLeft + heightSelectionStartOffset, y = heightFieldY + 5 * scale,
            width = heightSelectionEndOffset - heightSelectionStartOffset, height = heightFieldH - 10 * scale,
            color = C.accent_dim, layer = base + 8 })
    end
    draw.text(heightFieldText, { x = heightFieldX + heightFieldW * 0.5, y = heightFieldY + heightFieldH * 0.5,
        size = fontSize("small"), color = heightEditing and C.text or C.muted, font = F.medium,
        anchor = "center", layer = base + 9 })
    if heightEditing then
        local heightCaretX = math.min(heightFieldX + heightFieldW - 7 * scale,
            heightTextLeft + heightCaretOffset)
        draw.rect({ x = heightCaretX, y = heightFieldY + 7 * scale, width = 2 * scale,
            height = heightFieldH - 14 * scale, color = C.text, layer = base + 10 })
    end
    local qualityY = infoY + 208 * scale
    label("VIDEO QUALITY", x + padding, qualityY, fontSize("small"), C.muted,
        nil, base + 4, F.medium)
    draw.text(tostring(math.floor(quality + 0.5)) .. "%", {
        x = x + panelW - padding, y = qualityY,
        size = fontSize("body"), color = C.text, font = F.medium,
        anchor = "right", layer = base + 5,
    })

    local trackX = x + padding
    local trackW = math.max(1, panelW - padding * 2)
    local trackY = qualityY + 36 * scale
    local trackH = 7 * scale
    local ratio = quality / 100
    draw.rect({ x = trackX, y = trackY, width = trackW, height = trackH,
        color = C.hover, layer = base + 5 })
    if ratio > 0 then
        draw.rect({ x = trackX, y = trackY, width = trackW * ratio, height = trackH,
            color = C.accent, layer = base + 6 })
    end
    local thumbW = 14 * scale
    local thumbX = clamp(trackX + trackW * ratio - thumbW * 0.5,
        trackX, trackX + trackW - thumbW)
    draw.rect({ x = thumbX, y = trackY - 7 * scale, width = thumbW,
        height = 21 * scale, color = C.text, layer = base + 7 })
    ui.slider({ id = "editor_background_video_import_quality_slider",
        x = trackX, y = trackY - 10 * scale, width = trackW, height = 28 * scale,
        min = 0, max = 100, step = 1, value = quality,
        action = "editor.background_video_import.quality.change",
        release_action = "editor.background_video_import.quality.apply" })
    draw.text("Higher quality preserves more detail and creates a larger file.", {
        x = x + padding, y = trackY + 26 * scale, size = fontSize("small"),
        color = C.muted, font = F.regular, anchor = "top-left", layer = base + 5,
    })

    local footerY = y + panelH - 54 * scale
    local buttonH = 36 * scale
    local cancelW = 116 * scale
    local importW = 156 * scale
    UI.draw_button({ id = "editor_background_video_import_confirm",
        x = x + padding, y = footerY, width = importW, height = buttonH,
        label = "IMPORT VIDEO", action = "editor.background_video_import.confirm",
        variant = "primary", font = F.medium, text_size = fontSize("small"),
        hit_test_priority = 760, layer = base + 8 })
    UI.draw_button({ id = "editor_background_video_import_cancel",
        x = x + panelW - padding - cancelW, y = footerY,
        width = cancelW, height = buttonH, label = "CANCEL",
        action = "editor.background_video_import.cancel", variant = "secondary",
        font = F.medium, text_size = fontSize("small"),
        hit_test_priority = 760, layer = base + 8 })
end

local function drawPanelAnimationBankCopyModal(state, w, h, layer)
    if state.panel_copy_bank_modal_open ~= true then return end

    local scale = ACTIVE_SCALE
    local base = layer or 250
    local panelW = math.max(1, math.min(700 * scale, w - 40 * scale))
    local panelH = math.max(1, math.min(520 * scale, h - 40 * scale))
    local x = (w - panelW) * 0.5
    local y = (h - panelH) * 0.5
    local padding = 26 * scale
    local footerY = y + panelH - 54 * scale
    local contentW = math.max(1, panelW - padding * 2)
    local sources = state.panel_copy_bank_sources or {}
    local hasSource = #sources > 0 and tostring(state.panel_copy_bank_selected_source or "") ~= ""
    local selectedName = tostring(state.panel_copy_bank_selected_source_name or "")
    local preserveTiming = state.panel_copy_bank_preserve_timing == true

    -- The modal owns all pointer input while open, matching the visualizer and
    -- background-video import dialogs.
    ui.button({ id = "editor_panel_copy_bank_backdrop", x = 0, y = 0,
        width = w, height = h, action = "editor.panel_copy_bank.block" })
    draw.rect({ x = 0, y = 0, width = w, height = h,
        color = { r = 0, g = 0, b = 0, a = 205 }, layer = base })
    UI.draw_panel({ id = "editor_panel_copy_bank_panel", x = x, y = y,
        width = panelW, height = panelH, color = C.panel, alpha = 0.99, layer = base + 1 })
    draw.rect({ x = x, y = y, width = panelW, height = 3 * scale,
        color = C.accent, layer = base + 2 })

    draw.text("COPY ANIMATION BANK", {
        x = x + padding, y = y + 24 * scale, size = fontSize("heading"),
        color = C.text, font = F.medium, anchor = "top-left", layer = base + 3,
    })

    local intro = "Choose a difficulty, then merge its animation notes or replace the current bank."
    local introSize = fontSize("small")
    local introLineHeight = math.max(16 * scale, introSize * 1.25)
    local introLines = wrapMeasuredText(intro, contentW, introSize, F.regular)
    local introTop = y + 54 * scale
    for index, line in ipairs(introLines) do
        draw.text(line, {
            x = x + padding, y = introTop + (index - 1) * introLineHeight,
            size = introSize, color = C.muted, font = F.regular,
            anchor = "top-left", layer = base + 3,
        })
    end

    local sourceLabelY = introTop + #introLines * introLineHeight + 12 * scale
    label("SOURCE DIFFICULTY", x + padding, sourceLabelY,
        fontSize("small"), C.muted, nil, base + 3, F.medium)

    local sourceGap = 8 * scale
    local sourceButtonH = 42 * scale
    local sourceCols = 2
    local sourceW = (panelW - padding * 2 - sourceGap) / sourceCols
    local sourceTop = sourceLabelY + 26 * scale
    if #sources > 0 then
        for index, item in ipairs(sources) do
            local row = math.floor((index - 1) / sourceCols)
            local col = (index - 1) % sourceCols
            UI.draw_button({ id = item.id,
                x = x + padding + col * (sourceW + sourceGap),
                y = sourceTop + row * (sourceButtonH + sourceGap),
                width = sourceW, height = sourceButtonH,
                label = item.label, action = item.action, value = item.value,
                selected = item.selected == true,
                variant = item.selected == true and "primary" or "secondary",
                font = F.medium, text_size = fontSize("small"),
                hit_test_priority = 780, layer = base + 5 })
        end
    else
        draw.text("No other difficulty charts are available.", {
            x = x + padding, y = sourceTop + 10 * scale, size = fontSize("body"),
            color = C.muted, font = F.regular, anchor = "top-left", layer = base + 4,
        })
    end

    local sourceRows = math.max(1, math.ceil(#sources / sourceCols))
    local modeTop = sourceTop + sourceRows * (sourceButtonH + sourceGap) + 12 * scale
    if hasSource then
        draw.text("Selected: " .. selectedName, {
            x = x + padding, y = modeTop, size = fontSize("small"),
            color = C.text, font = F.medium, anchor = "top-left", layer = base + 4,
        })

        local modeDescription = "MERGE adds source notes; current notes win when positions conflict. OVERRIDE replaces the current animation bank."
        local modeSize = fontSize("small")
        local modeLineHeight = math.max(16 * scale, modeSize * 1.25)
        local modeLines = wrapMeasuredText(modeDescription, contentW, modeSize, F.regular)
        local modeTextTop = modeTop + 24 * scale
        for index, line in ipairs(modeLines) do
            draw.text(line, {
                x = x + padding, y = modeTextTop + (index - 1) * modeLineHeight,
                size = modeSize, color = C.muted, font = F.regular,
                anchor = "top-left", layer = base + 4,
            })
        end

        local preserveTop = modeTextTop + #modeLines * modeLineHeight + 10 * scale
        local preserveButtonH = 34 * scale
        UI.draw_button({ id = "editor_panel_copy_bank_preserve_timing",
            x = x + padding, y = preserveTop, width = contentW, height = preserveButtonH,
            label = preserveTiming and "PRESERVE ANIMATION TIMING · ON" or "PRESERVE ANIMATION TIMING · OFF",
            action = "editor.panel_copy_bank.preserve_timing",
            selected = preserveTiming,
            variant = preserveTiming and "primary" or "secondary",
            font = F.medium, text_size = fontSize("small"),
            text_color = preserveTiming and C.primary_text or C.text,
            hit_test_priority = 785, layer = base + 6 })

        local timingHelp = "ON keeps each cue's start and end at the same song time by recalculating destination ticks. OFF copies the source tick positions unchanged."
        local helpSize = fontSize("small")
        local helpLineHeight = math.max(16 * scale, helpSize * 1.2)
        local helpLines = wrapMeasuredText(timingHelp, contentW, helpSize, F.regular)
        local helpTop = preserveTop + preserveButtonH + 5 * scale
        for index, line in ipairs(helpLines) do
            draw.text(line, {
                x = x + padding, y = helpTop + (index - 1) * helpLineHeight,
                size = helpSize, color = C.muted, font = F.regular,
                anchor = "top-left", layer = base + 4,
            })
        end
    end

    local buttonH = 36 * scale
    local mergeW = 132 * scale
    local overrideW = 144 * scale
    local cancelW = 112 * scale
    local actionGap = 8 * scale
    local activeAction = hasSource
    UI.draw_button({ id = "editor_panel_copy_bank_merge",
        x = x + padding, y = footerY, width = mergeW, height = buttonH,
        label = "MERGE", action = activeAction and "editor.panel_copy_bank.merge" or "editor.panel_copy_bank.block",
        variant = "primary", font = F.medium, text_size = fontSize("small"),
        text_color = activeAction and C.primary_text or C.muted,
        hit_test_priority = 790, layer = base + 8 })
    UI.draw_button({ id = "editor_panel_copy_bank_override",
        x = x + padding + mergeW + actionGap, y = footerY, width = overrideW, height = buttonH,
        label = "OVERRIDE", action = activeAction and "editor.panel_copy_bank.override" or "editor.panel_copy_bank.block",
        variant = "secondary", font = F.medium, text_size = fontSize("small"),
        text_color = activeAction and C.text or C.muted,
        hit_test_priority = 790, layer = base + 8 })
    UI.draw_button({ id = "editor_panel_copy_bank_cancel",
        x = x + panelW - padding - cancelW, y = footerY,
        width = cancelW, height = buttonH, label = "CANCEL",
        action = "editor.panel_copy_bank.close", variant = "secondary",
        font = F.medium, text_size = fontSize("small"),
        hit_test_priority = 790, layer = base + 8 })
end

function init() end

function render()
    local s = chart_editor
    local w = math.max(1, screen.width)
    local h = math.max(1, screen.height)
    local scale = math.max(0.55, math.min(w / 1920, h / 1080))
    ACTIVE_SCALE = scale
    local margin = LAYOUT.margin * scale
    local gap = LAYOUT.gap * scale
    local toolbarW = math.min(LAYOUT.toolbar_rail_width * scale, w * 0.28)
    if s.panels_view == true then
        toolbarW = math.min(LAYOUT.panels_toolbar_width * scale, w * 0.28)
    end
    local dockX = w - margin - toolbarW

    local bottomActions = s.actions_left or {}
    local leftPadding = LAYOUT.bottom_action_padding * scale
    local leftContentW = math.max(1, w - margin * 2 - leftPadding * 2)
    local leftColumns = math.max(1, #bottomActions)
    if s.preview_mode == true then
        local playAction, previewAction, gameplayAction
        for _, item in ipairs(bottomActions) do
            local value = tonumber(item.value)
            if value == 0 then playAction = item end
            if value == 21 then previewAction = item end
            if value == 22 then gameplayAction = item end
        end
        local buttonGap = LAYOUT.bottom_action_gap * scale
        local buttonH = LAYOUT.bottom_action_height * scale
        -- Keep the three preview controls at the same width they use in the
        -- normal toolbar, but size the background to only this compact group.
        local buttonW = (leftContentW - buttonGap * (leftColumns - 1)) / leftColumns
        local stripW = leftPadding * 2 + buttonW * 3 + buttonGap * 2
        local stripH = leftPadding * 2 + buttonH
        local stripX = margin
        local stripY = h - margin - stripH
        ui.button({ id = "editor_bottom_left_panel", x = stripX, y = stripY,
            width = stripW, height = stripH, action = "editor.block" })
        draw.rect({ x = stripX, y = stripY, width = stripW, height = stripH,
            color = { r = 9, g = 9, b = 10, a = 224 }, layer = 10 })
        drawBottomActionButton(playAction, stripX + leftPadding, stripY + leftPadding,
            buttonW, buttonH, 12)
        drawBottomActionButton(previewAction, stripX + leftPadding + buttonW + buttonGap, stripY + leftPadding,
            buttonW, buttonH, 12)
        drawBottomActionButton(gameplayAction, stripX + leftPadding + (buttonW + buttonGap) * 2, stripY + leftPadding,
            buttonW, buttonH, 12)
        return
    end
    local leftPanelW = w - margin * 2
    local leftPanelH = LAYOUT.bottom_action_height * scale + leftPadding * 2
    local leftPanelY = h - margin - leftPanelH
    local rightStripH = s.panels_view == true
        and (16 + 32 * 4 + 4 * 3) * scale
        or (8 * 2 + 34 * 5 + 5 * 4) * scale
    local rightStripY = leftPanelY - LAYOUT.panel_gap * scale - rightStripH
    local actionWidth = math.min(LAYOUT.action_column_width * scale, w * 0.28)
    local actionX = w - margin - actionWidth

    -- A single full-width bottom strip holds every editor action in one row.
    ui.button({ id = "editor_bottom_left_panel", x = margin, y = leftPanelY,
        width = leftPanelW, height = leftPanelH, action = "editor.block" })
    draw.rect({ x = margin, y = leftPanelY, width = leftPanelW, height = leftPanelH,
        color = { r = 9, g = 9, b = 10, a = 224 }, layer = 10 })
    drawBottomActions(bottomActions, margin + leftPadding, leftPanelY + leftPadding,
        leftContentW, 12, leftColumns)

    -- Edit actions remain a single vertical column in the top-right corner.
    drawActionRail(s.actions_right, actionX, margin, actionWidth, 1)

    -- Scroll speed stays at the top-left, using the declared UI text sizes.
    local speedW = LAYOUT.scroll_speed_width * scale
    local speedH = 50 * scale
    panel("editor_scroll_speed", margin, margin, speedW, speedH, nil, 4)
    UI.draw_button({ id = "editor_speed_down", x = margin + 6 * scale, y = margin + 8 * scale,
        width = 34 * scale, height = 34 * scale, label = "−", action = "editor.speed", value = -1,
        font = F.medium, text_size = fontSize("body"), layer = 6 })
    label(s.scroll_speed, margin + 46 * scale, margin + 16 * scale,
        fontSize("body"), C.muted, nil, 6)
    UI.draw_button({ id = "editor_speed_up", x = margin + speedW - 40 * scale, y = margin + 8 * scale,
        width = 34 * scale, height = 34 * scale, label = "+", action = "editor.speed", value = 1,
        font = F.medium, text_size = fontSize("body"), layer = 6 })

    -- Keep the vertical timeline at the left edge. Lua draws its labels and the
    -- native slider forwards seek values to the existing C# playback code.
    local timelineX = margin
    local timelineY = margin + speedH + 10 * scale
    local timelineW = LAYOUT.timeline_width * scale
    local timelineH = math.max(220 * scale, leftPanelY - timelineY - 10 * scale)
    drawTimeline(s, timelineX, timelineY, timelineW, timelineH, 6)

    -- The chart health panel sits above the full-width bottom strip and beside
    -- the timeline, leaving the right-side tool rail clear.
    local problemX = timelineX + timelineW + gap
    local problemW = math.max(240 * scale, math.min(900 * scale, actionX - problemX - gap))
    local problemCount = num(s.problems_count, #(s.problems or {}))
    local problemsHeight = s.problems_expanded == true
        and (104 + math.min(LAYOUT.problem_rows, problemCount) * 44) * scale
        or 52 * scale
    local problemY = math.max(margin + 70 * scale, leftPanelY - problemsHeight - 10 * scale)
    drawProblems(s, problemX, problemY, problemW, 2)
    drawInfo(s, problemX, margin + speedH + 10 * scale,
        math.max(100 * scale, actionX - problemX - gap), problemY, 3, w)
    drawAuxDebug(s, w, margin, actionX, scale)

    -- Bank indicators use the same projected note-lane positions as the editor.
    drawBankButtons(s.banks, 0, 0, 0, 3)

    -- The right category rail sits above the full-width bottom row; expanded
    -- menus open to its left and align with their owning category.
    drawToolbar(s, w, dockX, rightStripY, toolbarW, 4)
    drawMeta(s, w, h, 100)

    -- Snap and metronome share the same anchored dropdown controller. The editor
    -- continues to own open state and action routing; the component owns popup
    -- placement, hitbox priority, clipping and long-list scrolling.
    if s.preview_editor_open ~= true and (s.section == "snap" or s.section == "metronome") then
        local items = s.section == "snap" and s.snap_options or s.metronome_options
        local targetActionValue = s.section == "snap" and 16 or 20
        local buttonGap = LAYOUT.bottom_action_gap * scale
        local buttonH = LAYOUT.bottom_action_height * scale
        local buttonW = (leftContentW - buttonGap * (leftColumns - 1)) / leftColumns
        local slots = bottomActionSlots(bottomActions, leftColumns)
        local anchorX, anchorY
        for _, slot in ipairs(slots) do
            if tonumber(slot.item.value) == targetActionValue then
                anchorX = margin + leftPadding + slot.col * (buttonW + buttonGap)
                anchorY = leftPanelY + leftPadding + slot.row * (buttonH + buttonGap)
                break
            end
        end
        if anchorX ~= nil and anchorY ~= nil then
            -- INFO is a modal overlay and must remain above this non-modal popup.
            local popupUnderInfo = s.meta_open == true
            UI.draw_dropdown({
                id = s.section == "snap" and "editor_snap" or "editor_metronome",
                x = anchorX, y = anchorY, width = buttonW, height = buttonH,
                open = true, placement = "up", options = items,
                row_height = 42 * scale, padding = 4 * scale,
                max_height = math.min(320 * scale, screen.height * 0.72),
                row_gap = 4 * scale,
                background_color = C.panel, alpha = 0.97,
                text_size = fontSize("body"), font = F.medium,
                layer = popupUnderInfo and 90 or 120,
                backdrop_priority = popupUnderInfo and -1 or 0,
                option_priority = popupUnderInfo and -1 or 10,
                dismiss_action = "editor.menu.close",
                scroll = true,
            })
        end
    end

    drawExportPopup(s, w, h, 150)
    drawDeleteDifficultyPopup(s, w, h, 170)
    drawCreateDifficultyPopup(s, w, h, 180)
    drawVisualizerSettings(s, w, h, 210)
    drawBackgroundVideoImportSettings(s, w, h, 230)
    drawPanelAnimationBankCopyModal(s, w, h, 250)
end

-- Retained only for the built-in C# emergency renderer. Normal chart editor
-- rendering is the Lua render() above; these values are never used to position
-- its controls.
return {
    layout = {
        edge_margin = 16, panel_padding = 5, panel_gap = 10,
        action_column_width = 166, action_button_height = 44, action_button_gap = 4,
        toolbar_width = 390, panels_toolbar_width = 200, left_toolbar_max_width = 960,
        left_toolbar_button_height = 40, left_toolbar_button_gap = 6,
        scroll_speed_width = 160, scroll_button_size = 34, action_button_gap = 7,
        metadata_panel_width = 660, metadata_panel_margin = 10,
        timeline_width = 126, problems_max_width = 900,
        problems_max_height = 300,
    },
    style = {
        button_font = F.medium, label_font = F.regular, header_font = F.regular,
        panel = C.panel, header = C.panel, button = C.button, hover = C.hover,
        pressed = C.pressed, selected_button = C.selected, text = C.text,
        primary_text = C.primary_text, muted_text = C.muted, accent = C.accent, danger = C.error,
    },
    labels = {},
}
