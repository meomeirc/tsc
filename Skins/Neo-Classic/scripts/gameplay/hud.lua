local M = {}
local background_panels = import("backgroundPanels")
local background = import("background")
local presentation = import("gameplay/hud/presentation")
local feedback = import("gameplay/hud/feedback")
local hud_config = {}

local native_draw = draw
local hud_fade_alpha = 1
local hud_fade_elapsed = 1
hud_config.HUD_FADE_IN_DURATION = 0.45

-- Keep the gameplay intro/outro holds in sync with the actual panel and light
-- presentation timelines. The stage label uses the same intro duration.
hud_config.INTRO_STAGE_POP_TIME = 0.20
hud_config.INTRO_STAGE_HOLD_TIME = 0.50
hud_config.INTRO_TOTAL_TIME = background_panels.intro_duration()
hud_config.INTRO_STAGE_FADE_TIME = math.max(
    0.001,
    hud_config.INTRO_TOTAL_TIME - hud_config.INTRO_STAGE_POP_TIME - hud_config.INTRO_STAGE_HOLD_TIME)
hud_config.OUTRO_TOTAL_TIME = background_panels.outro_duration()

local hud_draw = {}
local player_panel_sprite = nil
local chart_panel_sprite
local gauge_background_sprite
local gauge_fill_sprite
local gauge_frame_sprite
local level_panel_sprite
local max_combo_panel_sprite
local superflick_warning_inner_sprite
local superflick_warning_outer_sprite
local SUPERFLICK_WARNING_PULSE_PERIOD = 0.7
local superflick_warning_pulse_elapsed = 0

-- Neo Classic's compact center combo presentation.
local center_combo_digit_sprites = {}
local center_combo_digits_ready = false
local perfect_plus_judgement_font = nil
local perfect_plus_judgement_shadow = nil
local grade_panel_pop_font = nil
local center_combo_remaining = 0
local center_combo_pulse_remaining = 0
local center_judgement_history = {}
local center_judgement_counts_seen = {
    total = 0,
    perfect_plus = 0,
    perfect = 0,
    good = 0,
    miss = 0,
}

-- Rank changes animate only the grade in the right-side rank panel.
local GRADE_PANEL_POP_DURATION = 0.10
local grade_panel_pop_elapsed = 0
local grade_panel_pop_active = false
local last_grade_panel = nil
local rank_sound_display = { rank_up = true }
local hidden_rank_overlay_display = { rank_up = false, top_light = true }

local CENTER_COMBO_DIGIT_WIDTH = 59
local CENTER_COMBO_DIGIT_HEIGHT = 90
local CENTER_COMBO_DIGIT_GAP = -13
local CENTER_COMBO_LABEL_SIZE = 16
local CENTER_COMBO_LABEL_BOX_HEIGHT = 20
local CENTER_COMBO_LABEL_OVERLAP = 10
local CENTER_COMBO_LABEL_JUDGEMENT_GAP = 32
local CENTER_JUDGEMENT_COUNT = 5
local CENTER_JUDGEMENT_MOVE_TIME = 0.22
local CENTER_JUDGEMENT_POP_TIME = 0.12
local CENTER_JUDGEMENT_LINE_GAP = 28
local CENTER_JUDGEMENT_HISTORY_OFFSET = 40
local CENTER_JUDGEMENT_POP_SCALE = 2.00

local function fade_draw_options(options)
    if type(options) ~= "table" then return options end
    local copy = {}
    for key, value in pairs(options) do copy[key] = value end
    copy.alpha = (tonumber(options.alpha) or 1) * hud_fade_alpha
    return copy
end

hud_draw._text_faded = function(text, options)
    return native_draw.text(text, fade_draw_options(options))
end
hud_draw._rect_faded = function(options)
    return native_draw.rect(fade_draw_options(options))
end
hud_draw._sprite_faded = function(texture, options)
    return native_draw.sprite(texture, fade_draw_options(options))
end
hud_draw._line_faded = function(options)
    return native_draw.line(fade_draw_options(options))
end
hud_draw._group_faded = function(options, callback)
    local faded = fade_draw_options(options)
    if type(options) == "table" and options.frame_alpha ~= nil then
        faded.frame_alpha = (tonumber(options.frame_alpha) or 1) * hud_fade_alpha
    end
    return native_draw.group(faded, callback)
end
hud_draw._text_batch_faded = function(items, count)
    local faded = {}
    for index = 1, count do
        local item = items[index]
        if type(item) == "table" then
            local copy = {}
            for key, value in pairs(item) do copy[key] = value end
            if type(item.options) == "table" then
                copy.options = fade_draw_options(item.options)
            elseif item.alpha ~= nil then
                copy.alpha = (tonumber(item.alpha) or 1) * hud_fade_alpha
            end
            faded[index] = copy
        else
            faded[index] = item
        end
    end
    return native_draw.text_batch(faded, count)
end
hud_draw._line_batch_fast_faded = function(items, count, start_index)
    local faded = {}
    for index = 1, count do
        local item = items[index]
        if type(item) == "table" then
            local copy = {}
            for key, value in pairs(item) do copy[key] = value end
            copy.alpha = (tonumber(item.alpha) or 1) * hud_fade_alpha
            faded[index] = copy
        else
            faded[index] = item
        end
    end
    return native_draw.line_batch_fast(faded, count, start_index)
end

hud_draw.set_fade_active = function(active)
    if hud_draw._fade_active == active then return end
    hud_draw._fade_active = active
    if active then
        hud_draw.text = hud_draw._text_faded
        hud_draw.rect = hud_draw._rect_faded
        hud_draw.sprite = hud_draw._sprite_faded
        hud_draw.line = hud_draw._line_faded
        hud_draw.group = hud_draw._group_faded
        hud_draw.text_batch = hud_draw._text_batch_faded
        hud_draw.line_batch_fast = hud_draw._line_batch_fast_faded
    else
        hud_draw.text = native_draw.text
        hud_draw.rect = native_draw.rect
        hud_draw.sprite = native_draw.sprite
        hud_draw.line = native_draw.line
        hud_draw.group = native_draw.group
        hud_draw.text_batch = native_draw.text_batch
        hud_draw.line_batch_fast = native_draw.line_batch_fast
    end
end

hud_draw.set_fade_active(false)

local display = {
    background = true,
    background_tiles = true,
    background_stage_window = true,
    background_shadow = true,
    background_shadow_gradient = true,
    background_sparkles = true,
    background_bottom_gradient = true,
    background_top_gradient = true,
    background_panels = true,
    background_panel_bases = true,
    stage_lights = true,
    character_panels = true,
    character_flashes = true,
    stage = true,
    rank_up = true,
    top_light = true,
    clear = true,
    grade = true,
    judgement_counts = true,
    score = true,
    accuracy = true,
    gauge = true,
    judgement = true,
    combo = true,
    early_late = true,
    timing = true,
    hit_delta = true,
    player_panel = true,
    chart_panel = true,
    level_panel = true,
    duration_panel = true,
}

local editorDisplay = {
    combo = false,
    judgement = false,
    rank_up = false,
    gauge = false,
    accuracy = false,
    score = false,
    early_late = false,
    timing = false,
    grade = false,
    judgement_counts = false,
    player_panel = false,
    chart_panel = false,
    level_panel = false,
    duration_panel = false,
}

local resolved_display = {}
local function is_editor_mode()
    return game.editor_mode == true
end

local function refresh_display_config()
    local use_editor_display = is_editor_mode()
    local skin_display = game.skin_display
    local skin_display_revision = skin_display ~= nil and (skin_display.revision or 0) or 0
    if hud_draw._editor_mode == use_editor_display and
        hud_draw._skin_display_revision == skin_display_revision then
        return resolved_display
    end
    hud_draw._editor_mode = use_editor_display
    hud_draw._skin_display_revision = skin_display_revision
    for key, normal_value in pairs(display) do
        local value = normal_value
        if use_editor_display and editorDisplay[key] ~= nil then
            value = editorDisplay[key]
        end
        resolved_display[key] = value
    end

    if skin_display ~= nil then
        resolved_display.character_panels = resolved_display.character_panels ~= false and skin_display:Get("background_character_panels") ~= false
        resolved_display.background_panel_bases = resolved_display.background_panel_bases ~= false and skin_display:Get("background_character_panels") ~= false
        resolved_display.stage_lights = resolved_display.stage_lights ~= false and skin_display:Get("background_stage_lights") ~= false
        resolved_display.background_panels = resolved_display.background_panels ~= false and (
            resolved_display.background_panel_bases or resolved_display.character_panels or resolved_display.stage_lights)
        resolved_display.background_sparkles = resolved_display.background_sparkles ~= false and skin_display:Get("background_crowds") ~= false
        resolved_display.background_tiles = resolved_display.background_tiles ~= false and skin_display:Get("background_sky") ~= false
        resolved_display.background_stage_window = resolved_display.background_stage_window ~= false and skin_display:Get("background_window") ~= false
        resolved_display.background_shadow = resolved_display.background_shadow ~= false and skin_display:Get("background_floor") ~= false
        resolved_display.background_shadow_gradient = resolved_display.background_shadow_gradient ~= false and skin_display:Get("background_floor") ~= false
        resolved_display.background_top_gradient = resolved_display.background_top_gradient ~= false and skin_display:Get("background_floor") ~= false
        resolved_display.background_bottom_gradient = resolved_display.background_bottom_gradient ~= false and skin_display:Get("background_floor") ~= false
        resolved_display.lane_highlight = skin_display:Get("lane_touch_highlight") ~= false
        resolved_display.judgement_counts = resolved_display.judgement_counts ~= false and skin_display:Get("hud_judgement_counter") ~= false
        resolved_display.score = resolved_display.score ~= false and skin_display:Get("hud_score") ~= false
        resolved_display.grade = resolved_display.grade ~= false and skin_display:Get("hud_grade") ~= false
        resolved_display.accuracy = resolved_display.accuracy ~= false and skin_display:Get("hud_accuracy") ~= false
        resolved_display.gauge = resolved_display.gauge ~= false and skin_display:Get("hud_gauge") ~= false
        resolved_display.judgement = resolved_display.judgement ~= false and skin_display:Get("hud_judgement") ~= false
        resolved_display.combo = resolved_display.combo ~= false and skin_display:Get("hud_combo") ~= false
        resolved_display.early_late = resolved_display.early_late ~= false and skin_display:Get("hud_early_late") ~= false
        resolved_display.timing = resolved_display.timing ~= false and skin_display:Get("hud_timing") ~= false
        resolved_display.hit_delta = resolved_display.hit_delta ~= false and skin_display:Get("hud_hit_delta_bars") ~= false
        resolved_display.stage = resolved_display.stage ~= false and skin_display:Get("events_intro_text") ~= false
        resolved_display.rank_up = resolved_display.rank_up ~= false and skin_display:Get("events_rank_up_animation") ~= false
        resolved_display.clear = resolved_display.clear ~= false and skin_display:Get("events_clear_animation") ~= false
    end
    return resolved_display
end



hud_config.CLEAR_POP_TIME = 0.22
hud_config.CLEAR_HOLD_TIME = 0.55
hud_config.CLEAR_FADE_TIME = 0.55
hud_config.CLEAR_FLASH_TIME = 0.14
hud_config.CLEAR_TEXT_SIZE = 256
hud_config.CLEAR_RASTER_SIZE = 256
hud_config.CLEAR_POP_SCALE = 2.75
hud_config.CLEAR_FLASH_ALPHA = 0.5

hud_config.RANK_UP_GRADIENT_TIME = 0.70
hud_config.RANK_UP_TEXT_POP_TIME = 0.10
hud_config.RANK_UP_TEXT_HOLD_TIME = 1.00
hud_config.RANK_UP_TEXT_FADE_TIME = 1.00

hud_config.RANK_UP_GRADE_DELAY = 1.00
hud_config.RANK_UP_GRADE_FADE_IN_TIME = 0.50
hud_config.RANK_UP_GRADE_HOLD_TIME = 3.00
hud_config.RANK_UP_GRADE_FADE_OUT_TIME = 0.50
hud_config.RANK_UP_TOTAL_TIME =
    hud_config.RANK_UP_GRADE_DELAY +
    hud_config.RANK_UP_GRADE_FADE_IN_TIME +
    hud_config.RANK_UP_GRADE_HOLD_TIME +
    hud_config.RANK_UP_GRADE_FADE_OUT_TIME

hud_config.RANK_UP_LABEL_HOLD_TIME = 0.25
hud_config.RANK_UP_LABEL_REVEAL_TIME = 1.00
hud_config.RANK_UP_LABEL_CHARS = { "R", "A", "N", "K" }

hud_config.RANK_UP_RASTER_SIZE = 256
hud_config.RANK_UP_START_SIZE = 300
hud_config.RANK_UP_END_SIZE = 256
hud_config.RANK_UP_TEXT_ALPHA = 0.80
hud_config.RANK_UP_GRADE_ALPHA = 1.00
hud_config.RANK_UP_LABEL_ALPHA = 1.00
hud_config.RANK_UP_UP_SIZE = 1.00
hud_config.RANK_UP_RANK_SIZE = 0.50
hud_config.RANK_UP_UP_Y = 55
hud_config.RANK_UP_RANK_Y = -82

hud_config.RANK_UP_GRADIENT_WIDTH = 0.25
hud_config.RANK_UP_GRADIENT_HEIGHT = 1.00
hud_config.RANK_UP_GRADIENT_START_ALPHA = 1.00
hud_config.RANK_UP_GRADIENT_END_ALPHA = 0.50

hud_config.RANK_UP_LABEL_SIZE = 32
hud_config.RANK_UP_LABEL_SPACING = 4
hud_config.RANK_UP_LABEL_Y = 190
hud_config.RANK_UP_LABEL_CHAR_WIDTH = 0.62
hud_config.RANK_UP_LABEL_MASK_HEIGHT = 1.20
hud_config.RANK_UP_LABEL_MASK_PADDING = 1.00

hud_config.RANK_UP_GRADE_SIZE = 128
hud_config.RANK_UP_GRADE_Y = 55
hud_config.RANK_UP_GRADE_OUTLINE = 1.5
hud_config.RANK_UP_GRADE_SHADOW_X = 4
hud_config.RANK_UP_GRADE_SHADOW_Y = 4
hud_config.RANK_UP_GRADE_SHADOW_ALPHA = 0.32

hud_config.RANK_UP_BLACK_LAYER = -90

hud_config.RANK_UP_GRADIENT_LAYER = -89
hud_config.RANK_UP_TEXT_LAYER = -88
hud_config.RANK_UP_LABEL_TEXT_LAYER = -87
hud_config.RANK_UP_LABEL_MASK_LAYER = -86
hud_config.RANK_UP_GRADE_LAYER = -85


hud_config.SCORE_FONT = "Roboto-Regular.ttf"
hud_config.LIGHT_FONT = "Roboto-Light.ttf"
hud_config.MEDIUM_FONT = "Roboto-Medium.ttf"
hud_config.BOLD_FONT = "Roboto-Bold.ttf"
hud_config.BOLD_ITALIC_FONT = "Roboto-BoldItalic.ttf"
hud_config.BLACKITALIC_FONT = "Roboto-BlackItalic.ttf"
hud_config.RANK_UP_BLACK_FONT = "Roboto-Black.ttf"
hud_config.RANK_UP_REGULAR_FONT = "Roboto-Regular.ttf"
hud_config.RANK_UP_BLACK_CHARS = "RANKUPCBASP+"

hud_config.SCORE_SIZE = 48
hud_config.SCORE_X = 40
hud_config.SCORE_Y = 78

hud_config.SCORE_SHADOW_X = 3
hud_config.SCORE_SHADOW_Y = 3
hud_config.SCORE_SHADOW_ALPHA = 0.75

hud_config.ACC_SIZE = 40
hud_config.ACC_X = 40
hud_config.ACC_Y = 136

hud_config.ACC_SHADOW_X = 2
hud_config.ACC_SHADOW_Y = 2
hud_config.ACC_SHADOW_ALPHA = 0.75

hud_config.SCORE_COLOR = "#F5BE18"
hud_config.WHITE = "#FFFFFF"

hud_config.GAUGE_WIDTH = 360
hud_config.GAUGE_X_MARGIN = 40
hud_config.GAUGE_TOP = 42

hud_config.GAUGE_NUMBER_SIZE = 30
hud_config.GAUGE_NUMBER_GAP = 12

hud_config.GAUGE_NINE_SLICE = {
    left = 80,
    right = 50,
    top = 0,
    bottom = 0
}

hud_config.GAUGE_SHADOW_X = 2
hud_config.GAUGE_SHADOW_Y = 2
hud_config.GAUGE_SHADOW_ALPHA = 0.75

hud_config.GRADE_UI = {
    x = 40,
    y = 42,
    width = 480,
    thickness = 3,
    label_size = 30,
    steps = {
        { label = "C", key = "c", fallback = 0 },
        { label = "B", key = "b", fallback = 2500000 },
        { label = "A", key = "a", fallback = 5000000 },
        { label = "S", key = "s", fallback = 7500000 },
        { label = "S+", key = "s_plus", fallback = 10000000 },
        { label = "SP", key = "sp", fallback = 11000000 },
    },
    track = { start = {0, 0}, finish = {0, 0}, width = 0, color = hud_config.WHITE, alpha = 0.5, layer = 0 },
    fill = { start = {0, 0}, finish = {0, 0}, width = 0, color = hud_config.SCORE_COLOR, alpha = 1, layer = 0 },
}

hud_config.JUDGEMENT_WIDTH = 220
hud_config.JUDGEMENT_PULSE = 1.50
hud_config.JUDGEMENT_PULSE_TIME = 0.2
hud_config.JUDGEMENT_FADE_TIME = 0.50

hud_config.COMBO_DIGIT_WIDTH = 100
hud_config.COMBO_GAP = -50
hud_config.COMBO_BOTTOM = 34
hud_config.COMBO_PULSE = 1.5
hud_config.COMBO_PULSE_TIME = 0.2
hud_config.COMBO_FADE_TIME = 0.50

hud_config.EARLY_LATE_HEIGHT = 28
hud_config.EARLY_LATE_BOTTOM = 290
hud_config.EARLY_LATE_PULSE = 1.10
hud_config.EARLY_LATE_PULSE_TIME = 0.25
hud_config.EARLY_LATE_FADE_TIME = 0.25

hud_config.TIMING_OFFSET_HEIGHT = 22
hud_config.TIMING_OFFSET_BOTTOM = 257
hud_config.TIMING_OFFSET_PULSE = 1.05
hud_config.TIMING_OFFSET_PULSE_TIME = 0.20
hud_config.TIMING_OFFSET_FADE_TIME = 0.20
-- Place timing feedback beside the live judgement sprite rather than below it.
-- Offsets include clearance for the judgement sprite at its largest pulse size.
hud_config.EARLY_LATE_X_OFFSET = -225
hud_config.TIMING_OFFSET_X_OFFSET = 225
hud_config.TIMING_FEEDBACK_Y = 0.32

hud_config.HIT_DELTA_RANGE_MS = 120
hud_config.HIT_DELTA_MAX_ENTRIES = 20
hud_config.HIT_DELTA_LIFETIME = 5.0
hud_config.HIT_DELTA_WIDTH = 360
hud_config.HIT_DELTA_HEIGHT = 34
hud_config.HIT_DELTA_TOP = 58.5
hud_config.HIT_DELTA_LINE_WIDTH = 2
hud_config.HIT_DELTA_ZERO_WIDTH = 1

hud_config.JUDGEMENT_COUNT_UI = {
    { label = "P+", key = "perfect_plus", center_offset = -270 },
    { label = "P",  key = "perfect",      center_offset = -90 },
    { label = "G",  key = "good",         center_offset = 90 },
    { label = "M",  key = "miss",         center_offset = 270 },
}

presentation.configure(hud_config)
feedback.configure(hud_config)

local function normalize_judgement_label(judgement, fallback)
    local raw = tostring(judgement or fallback or "MISS")
    local key = string.lower(raw):gsub("[%s%-]+", "_")
    key = key:gsub("perfectplus", "perfect_plus")

    if key == "perfect_plus" or key == "perfect+" or key == "p+" then
        return "PERFECT PLUS", "perfect_plus"
    elseif key == "perfect" or key == "p" then
        return "PERFECT", "perfect"
    elseif key == "good" or key == "g" then
        return "GOOD", "good"
    elseif key == "miss" or key == "m" then
        return "MISS", "miss"
    end

    return string.upper(raw), key
end

local function push_center_judgement(judgement)
    local label, kind = normalize_judgement_label(judgement, "MISS")

    -- Existing entries move together. A newly added entry finishes its pop
    -- animation before it starts moving down to its next slot.
    for index, entry in ipairs(center_judgement_history) do
        entry.from_slot = entry.slot or (index - 1)
        entry.target_slot = index
        entry.from_alpha = entry.alpha or math.max(0.2, 1 - (index - 1) * 0.2)
        entry.target_alpha = math.max(0.2, 1 - index * 0.2)
        entry.move_elapsed = 0
    end

    table.insert(center_judgement_history, 1, {
        text = label,
        kind = kind,
        from_slot = 0,
        target_slot = 0,
        slot = 0,
        from_alpha = 1,
        target_alpha = 1,
        alpha = 1,
        scale = CENTER_JUDGEMENT_POP_SCALE,
        pop_elapsed = 0,
        move_elapsed = CENTER_JUDGEMENT_MOVE_TIME,
    })

    while #center_judgement_history > CENTER_JUDGEMENT_COUNT do
        table.remove(center_judgement_history)
    end
end

local function read_center_judgement_counts()
    local judgements = game ~= nil and game.judgements or nil
    if judgements == nil then return nil end

    return {
        total = math.max(0, tonumber(judgements.total) or 0),
        perfect_plus = math.max(0, tonumber(judgements.perfect_plus) or 0),
        perfect = math.max(0, tonumber(judgements.perfect) or 0),
        good = math.max(0, tonumber(judgements.good) or 0),
        miss = math.max(0, tonumber(judgements.miss) or 0),
    }
end

local function reset_center_judgement_counts()
    local counts = read_center_judgement_counts()
    if counts ~= nil then
        center_judgement_counts_seen = counts
    else
        center_judgement_counts_seen = {
            total = 0,
            perfect_plus = 0,
            perfect = 0,
            good = 0,
            miss = 0,
        }
    end
end

local function update_center_judgement_counts()
    local counts = read_center_judgement_counts()
    if counts == nil then return end

    local previous = center_judgement_counts_seen
    if counts.total < (previous.total or 0) then
        center_judgement_counts_seen = counts
        return
    end

    local added = {
        perfect_plus = math.max(0, counts.perfect_plus - (previous.perfect_plus or 0)),
        perfect = math.max(0, counts.perfect - (previous.perfect or 0)),
        good = math.max(0, counts.good - (previous.good or 0)),
        miss = math.max(0, counts.miss - (previous.miss or 0)),
    }

    -- Judgement counters include sustained-note ticks. Add one history entry
    -- for every increment, so a GOOD hold produces repeated GOOD entries.
    for _, kind in ipairs({ "perfect_plus", "perfect", "good", "miss" }) do
        for _ = 1, added[kind] do
            push_center_judgement(kind)
        end
    end

    center_judgement_counts_seen = counts
end

local function update_center_judgement_history(dt)
    local pop_duration = math.max(0.001, CENTER_JUDGEMENT_POP_TIME)
    local move_duration = math.max(0.001, CENTER_JUDGEMENT_MOVE_TIME)
    local frame_dt = math.max(0, tonumber(dt) or 0)

    for _, entry in ipairs(center_judgement_history) do
        local remaining_dt = frame_dt
        local pop_elapsed = entry.pop_elapsed or pop_duration

        -- New judgements shrink from 2x to 1x. Any queued downward movement
        -- waits until this faster pop is complete, even when another note arrives quickly.
        if pop_elapsed < pop_duration then
            local pop_step = math.min(remaining_dt, pop_duration - pop_elapsed)
            pop_elapsed = pop_elapsed + pop_step
            remaining_dt = remaining_dt - pop_step
            entry.pop_elapsed = pop_elapsed

            local pop_t = math.min(1, pop_elapsed / pop_duration)
            local pop_eased = 1 - (1 - pop_t) * (1 - pop_t) * (1 - pop_t)
            entry.scale = 1 + (CENTER_JUDGEMENT_POP_SCALE - 1) * (1 - pop_eased)
        else
            entry.pop_elapsed = pop_duration
            entry.scale = 1
        end

        if entry.pop_elapsed >= pop_duration then
            if remaining_dt > 0 and (entry.move_elapsed or 0) < move_duration then
                entry.move_elapsed = math.min(move_duration, (entry.move_elapsed or 0) + remaining_dt)
                local move_t = math.min(1, entry.move_elapsed / move_duration)
                local move_eased = 1 - (1 - move_t) * (1 - move_t) * (1 - move_t)
                entry.slot = entry.from_slot + (entry.target_slot - entry.from_slot) * move_eased
                entry.alpha = entry.from_alpha + (entry.target_alpha - entry.from_alpha) * move_eased
            elseif (entry.move_elapsed or 0) >= move_duration then
                entry.slot = entry.target_slot
                entry.alpha = entry.target_alpha
            end
        end
    end
end

local function reset_center_feedback()
    center_combo_remaining = 0
    center_combo_pulse_remaining = 0
    center_judgement_history = {}
    reset_center_judgement_counts()
end

local function reset_state()
    presentation.reset()
    feedback.reset()
    reset_center_feedback()
    grade_panel_pop_elapsed = 0
    grade_panel_pop_active = false
    last_grade_panel = tostring(game.grade or "")
end


local HUD_COLORS = {
    panel = "#07111D",
    accent = "#F5BE18",
    text = "#F4F6F8",
    track = "#394653",
    gauge = "#E9B81D",
}

local function interpolate_hex_color(from_color, to_color, amount)
    local fr, fg, fb = tostring(from_color):match("^#?(%x%x)(%x%x)(%x%x)$")
    local tr, tg, tb = tostring(to_color):match("^#?(%x%x)(%x%x)(%x%x)$")
    if fr == nil or tr == nil then return to_color end

    local t = math.max(0, math.min(1, tonumber(amount) or 0))
    local function mix(a, b)
        return math.floor(tonumber(a, 16) + (tonumber(b, 16) - tonumber(a, 16)) * t + 0.5)
    end
    return string.format("#%02X%02X%02X", mix(fr, tr), mix(fg, tg), mix(fb, tb))
end

local function get_grade_panel_pop_style()
    if not grade_panel_pop_active then
        return 1, "#FFFFFF"
    end

    local t = math.max(0, math.min(1, grade_panel_pop_elapsed / GRADE_PANEL_POP_DURATION))
    -- Match Default's rank-up text: a smoothstep pop, rather than the slower
    -- cubic-out easing used by the first panel version.
    local eased = t * t * (3 - 2 * t)
    return 1.5 - 0.5 * eased,
        interpolate_hex_color(HUD_COLORS.accent, "#FFFFFF", eased)
end

local function format_hud_score(value)
    local number = math.floor(tonumber(value) or 0)
    local sign = ""
    if number < 0 then
        sign = "-"
        number = math.abs(number)
    end
    local result = tostring(number)
    while true do
        local replaced
        result, replaced = result:gsub("^(%d+)(%d%d%d)", "%1,%2")
        if replaced == 0 then break end
    end
    return sign .. result
end

local function ease_out_cubic01(value)
    value = math.max(0, math.min(1, value))
    local inverse = 1 - value
    return 1 - inverse * inverse * inverse
end

local function ease_in_cubic01(value)
    value = math.max(0, math.min(1, value))
    return value * value * value
end

local function draw_incoming_superflick_warning(side, target_bank, family, eta, outer_edge_x)
    local width = math.max(1, tonumber(screen.width) or 1)
    local height = math.max(1, tonumber(screen.height) or 1)
    local ref = math.max(0.5, tonumber(screen.ref_scale) or 1)
    local frame_height = 130 * ref
    local edge_inset = 6 * ref
    local center_y = height * 0.5
    local enter_duration = 0.07
    local exit_duration = 0.07

    eta = tonumber(eta)
    outer_edge_x = tonumber(outer_edge_x)
    if eta == nil or outer_edge_x == nil or eta < -exit_duration or eta > 2 then
        return
    end

    local is_left = side == "left"
    local is_inner = family == "inner"
    local warning_sprite
    if is_inner then
        warning_sprite = superflick_warning_inner_sprite
    else
        warning_sprite = superflick_warning_outer_sprite
    end
    local frame_width = frame_height
    if warning_sprite ~= nil then
        local texture_width = tonumber(warning_sprite.width) or 0
        local texture_height = tonumber(warning_sprite.height) or 0
        if texture_width > 0 and texture_height > 0 then
            frame_width = frame_height * texture_width / texture_height
        end
    end

    -- Expand from the center of the warning's anchored position. Entrance uses
    -- cubic ease-out; exit uses cubic ease-in so the collapse starts gently and
    -- accelerates toward zero width. Height remains constant throughout.
    local expand_progress
    if eta >= 0 then
        expand_progress = ease_out_cubic01((2 - eta) / enter_duration)
    else
        expand_progress = 1 - ease_in_cubic01((-eta) / exit_duration)
    end
    if expand_progress <= 0.001 then
        return
    end

    local direction = is_left and -1 or 1
    local target_x = outer_edge_x - direction * (frame_width * 0.5 + edge_inset)
    target_x = math.max(frame_width * 0.5 + 2 * ref,
        math.min(width - frame_width * 0.5 - 2 * ref, target_x))
    local animated_frame_width = math.max(1, frame_width * expand_progress)
    local top = center_y - frame_height * 0.5
    local left = target_x - animated_frame_width * 0.5
    local bank_label = tostring(target_bank or "?K")
    local family_label = is_inner and "INNER" or "OUTER"

    -- Both text lines pulse together; the frame remains fully opaque. Keep
    -- the pulse independent of the horizontal expansion/collapse animation.
    local pulse_phase = (superflick_warning_pulse_elapsed / SUPERFLICK_WARNING_PULSE_PERIOD) * (math.pi * 2)
    local text_opacity = 0.75 + 0.25 * math.sin(pulse_phase)

    -- Warning art uses the same source orientation as the SuperFlick indicator:
    -- the unflipped texture faces left. Left/outer and right/inner face left;
    -- left/inner and right/outer are mirrored to face right.
    local flip_x = is_left == is_inner
    if warning_sprite ~= nil then
        hud_draw.sprite(warning_sprite, {
            x = target_x,
            y = center_y,
            width = animated_frame_width,
            height = frame_height,
            anchor = "center",
            flip_x = flip_x,
            color = "#FFFFFF",
            alpha = 1,
            layer = 0,
        })
    else
        -- Keep a readable placeholder if the optional warning artwork has not
        -- been installed in this skin yet.
        local border_size = 4 * ref
        hud_draw.rect({
            x = left,
            y = top,
            width = animated_frame_width,
            height = frame_height,
            anchor = "top-left",
            color = "#F3B91D",
            alpha = 1,
            layer = 0,
        })
        hud_draw.rect({
            x = left + border_size,
            y = top + border_size,
            width = math.max(1, animated_frame_width - border_size * 2),
            height = math.max(1, frame_height - border_size * 2),
            anchor = "top-left",
            color = "#07121D",
            alpha = 1,
            layer = 0,
        })
    end

    hud_draw.text(bank_label, {
        x = target_x,
        y = center_y - 10 * ref,
        width = math.max(1, frame_width * 0.88),
        height = frame_height * 0.52,
        anchor = "center",
        align = "center",
        size = 52 * ref,
        scale = { x = expand_progress, y = 1 },
        color = "#FFFFFF",
        font = hud_config.BOLD_ITALIC_FONT,
        alpha = text_opacity,
        layer = 0,
    })
    hud_draw.text(family_label, {
        x = target_x,
        y = center_y + 23 * ref,
        width = math.max(1, frame_width * 0.88),
        height = 22 * ref,
        anchor = "center",
        align = "center",
        size = 16 * ref,
        letter_spacing = 1.6 * ref,
        scale = { x = expand_progress, y = 1 },
        color = "#FFFFFF",
        font = hud_config.BOLD_FONT,
        alpha = text_opacity,
        layer = 0,
    })
end

local function draw_incoming_superflick_warnings()
    if game.superflick_warning_left_active == true then
        draw_incoming_superflick_warning(
            "left",
            game.superflick_warning_left_target_bank,
            game.superflick_warning_left_family,
            game.superflick_warning_left_seconds_until,
            game.superflick_warning_left_outer_edge_x)
    end
    if game.superflick_warning_right_active == true then
        draw_incoming_superflick_warning(
            "right",
            game.superflick_warning_right_target_bank,
            game.superflick_warning_right_family,
            game.superflick_warning_right_seconds_until,
            game.superflick_warning_right_outer_edge_x)
    end
end

local function draw_neo_classic_hud(display)
    local s = screen
    local ref = s.ref_scale or 1
    local width = s.width
    local height = s.height
    local margin = 0 * ref
    local top = 28 * ref
    local left_width = math.min(600 * ref, width * 0.36)
    local right_width = math.min(720 * ref, width * 0.43)
    local header_height = 61 * ref
    local pad = 20 * ref
    local label_size = 16 * ref
    local small_size = 17 * ref
    local value_size = 27 * ref
    local big_size = 48 * ref
    local medium_size = 23 * ref
    local light = hud_config.LIGHT_FONT
    local medium = hud_config.MEDIUM_FONT
    local bold = hud_config.BOLD_FONT
    local bold_italic = hud_config.BLACKITALIC_FONT
    local difficulty_name = string.upper(tostring(game.difficulty_name or game.difficulty or ""))
    local difficulty_color = tostring(game.difficulty_color or "#FFFFFF")
    local gauge = game.gauge
    local right_x = width - margin - right_width
    local level_y = top + header_height + 12 * ref
    local level_height = 40 * ref

    if display.player_panel ~= false then
        -- TOP LEFT 1: a sprite-backed player panel with two automatically laid-out
        -- text groups. The fallback rectangle is only used until hud-player.png is
        -- supplied in this skin's textures directory.
        local gauge_mode = gauge ~= nil and string.upper(tostring(gauge.type or "hard")) or "HARD"
        local player_panel_options = {
            id = "player_panel",
            frame = player_panel_sprite,
            frame_color = HUD_COLORS.accent,
            x = margin,
            y = top,
            height = header_height,
            anchor = "top-left",
            layout = "horizontal",
            gap = 50 * ref,
            align = "center",
            frame_layer = 18,
            frame_alpha = 1,
        }
        if player_panel_sprite == nil then
            hud_draw.rect({
                id = "player_panel_fallback",
                x = margin, y = top, width = left_width, height = header_height,
                color = HUD_COLORS.accent, alpha = 0.20, layer = 18,
            })
            hud_draw.rect({
                parent = "player_panel_fallback",
                x = 0, y = 0, width = math.max(2, 3 * ref), height = header_height,
                color = HUD_COLORS.accent, alpha = 0.9, layer = 19,
            })
            player_panel_options.parent = "player_panel_fallback"
            player_panel_options.x = 0
            player_panel_options.y = 0
            player_panel_options.width = left_width
        end

        hud_draw.group(player_panel_options, function()
            hud_draw.group({
                width = "30%",
                layout = "vertical",
                gap = 0 * ref,
                pad_x = 24 * ref,
                pad_y = 3 * ref,
            }, function()
                hud_draw.text("GAUGE MODE", {
                    spacing = "10%",
                    height= 19,
                    x = 10,
                    size = label_size * ref,
                    max_width = 150 * ref,
                    fit = "shrink",
                    min_scale = 0.72,
                    color = HUD_COLORS.text,
                    font = bold,
                    layer = 20,
                })
                hud_draw.text(gauge_mode, {
                    spacing = "10%",
                    height = 28,
                    size = value_size * ref,
                    max_width = 150 * ref,
                    fit = "shrink",
                    min_scale = 0.72,
                    color = HUD_COLORS.accent,
                    font = bold,
                    layer = 20,
                })
            end)

            hud_draw.group({
                width = "50%",
                layout = "vertical",
                gap = 0 * ref,
                pad_x = 10 * ref,
                pad_y = 3 * ref,
            }, function()
                hud_draw.text("GUEST", {
                    height = 28,
                    width = "fill",
                    anchor = "center",
                    size = value_size * ref,
                    max_width = 120 * ref,
                    fit = "shrink",
                    min_scale = 0.72,
                    color = HUD_COLORS.text,
                    font = bold_italic,
                    layer = 20,
                })
                hud_draw.text("PLAYER", {
                    spacing = "10%",
                    height = 19,
                    size = label_size   * ref,
                    max_width = 120 * ref,
                    fit = "shrink",
                    min_scale = 0.72,
                    color = HUD_COLORS.text,
                    font = bold_italic,
                    layer = 20,
                })
            end)
        end)

    end

    if display.chart_panel ~= false then
        -- TOP RIGHT 1: chart panel. Its texture is the horizontal mirror of the
        -- player panel, so the two text columns are mirrored as well: song/artist
        -- occupies the left column, while difficulty occupies the right column.
        local chart_metadata_group_width = right_width * 0.50
        local chart_metadata_pad_x = 10 * ref
        local chart_metadata_text_width = math.max(1,
            chart_metadata_group_width - chart_metadata_pad_x * 2)
        local chart_panel_options = {
            id = "chart_panel",
            frame = chart_panel_sprite,
            x = width - margin,
            y = top,
            height = header_height,
            anchor = "top-right",
            layout = "horizontal",
            gap = 50 * ref,
            align = "center",
            justify = "end",
            frame_color = difficulty_color,
            frame_layer = 18,
            frame_alpha = 1,
        }
        if chart_panel_sprite == nil then
            hud_draw.rect({
                id = "chart_panel_fallback",
                x = right_x, y = top, width = right_width, height = header_height,
                color = HUD_COLORS.panel, alpha = 0.66, layer = 18,
            })
            hud_draw.rect({
                parent = "chart_panel_fallback",
                x = right_width - math.max(2, 3 * ref), y = 0,
                width = math.max(2, 3 * ref), height = header_height,
                color = difficulty_color, alpha = 0.9, layer = 19,
            })
            chart_panel_options.parent = "chart_panel_fallback"
            chart_panel_options.x = 0
            chart_panel_options.y = 0
            chart_panel_options.width = right_width
            chart_panel_options.anchor = "top-left"
        end

        hud_draw.group(chart_panel_options, function()
            -- Mirrored player-panel right column: value first, then its label.
            hud_draw.group({
                width = "50%",
                layout = "vertical",
                gap = 0 * ref,
                pad_x = chart_metadata_pad_x,
                pad_y = 3 * ref,
            }, function()
                -- Match the mirrored GUEST / PLAYER typography from the player
                -- panel. Both lines share the exact same measured width boundary.
                hud_draw.text(tostring(game.song_name or ""), {
                    height = 28,
                    width = "fill",
                    anchor = "center",
                    size = value_size * ref,
                    max_width = chart_metadata_text_width,
                    fit = "shrink",
                    min_scale = 0.72,
                    color = HUD_COLORS.text,
                    font = bold_italic,
                    layer = 20,
                })
                hud_draw.text(tostring(game.artist or ""), {
                    spacing = "10%",
                    height = 19,
                    width = "fill",
                    anchor = "top-right",
                    size = label_size * ref,
                    max_width = chart_metadata_text_width,
                    fit = "shrink",
                    min_scale = 0.72,
                    color = HUD_COLORS.text,
                    font = bold_italic,
                    layer = 20,
                })
            end)

            -- Mirrored player-panel left column: label first, then its value.
            hud_draw.group({
                width = "30%",
                layout = "vertical",
                gap = 0 * ref,
                pad_x = 24 * ref,
                pad_y = 3 * ref,
            }, function()
                hud_draw.text("DIFFICULTY", {
                    spacing = "10%",
                    height = 19,
                    width = "fill",
                    anchor = "top-right",
                    size = label_size * ref,
                    max_width = "100%",
                    fit = "shrink",
                    min_scale = 0.72,
                    color = HUD_COLORS.text,
                    font = bold,
                    layer = 20,
                })
                hud_draw.text(difficulty_name, {
                    spacing = "10%",
                    height = 28,
                    width = "fill",
                    anchor = "top-right",
                    size = value_size * ref,
                    max_width = "100%",
                    fit = "shrink",
                    min_scale = 0.72,
                    color = difficulty_color,
                    font = bold,
                    layer = 20,
                })
            end)
        end)

    end

    -- LEFT 2: three-sprite gauge with its percentage alongside it.
    -- The gauge and percentage share one horizontal group so both can use
    -- center-left anchoring and remain vertically aligned.
    local gauge_y = top + header_height + 12 * ref
    local gauge_height = 72 * ref
    if display.gauge ~= false then
        local gauge_value = gauge ~= nil and tonumber(gauge.value or gauge.easy) or 0
        gauge_value = math.max(0, math.min(100, gauge_value or 0))

        local gauge_percent_width = 76 * ref
        local gauge_gap = 12 * ref
        local bar_width = math.max(1,
            left_width - pad * 2 - gauge_percent_width - gauge_gap)
        local bar_height = 32 * ref

        hud_draw.group({
            id = "gauge_panel",
            x = margin,
            y = gauge_y,
            width = left_width,
            height = gauge_height,
            layout = "horizontal",
            gap = gauge_gap,
            pad_x = pad,
            -- Center both equal-height children on the same vertical axis.
            align = "center",
        }, function()
            -- Keep the three gauge sprites stacked in their own layout box.
            hud_draw.group({
                width = bar_width,
                height = bar_height,
                anchor = "center-left",
                layout = "none",
            }, function()
                -- Sprite dimensions must be explicit: the draw.sprite API does
                -- not support the layout-only "fill" size keyword.
                local gauge_sprite_options = {
                    x = 0,
                    y = 0,
                    width = bar_width,
                    height = bar_height,
                    anchor = "top-left",
                    alpha = 1,
                    nine_slice = hud_config.GAUGE_NINE_SLICE,
                    layer = 19,
                }

                if gauge_background_sprite ~= nil and gauge_fill_sprite ~= nil and gauge_frame_sprite ~= nil then
                    hud_draw.sprite(gauge_background_sprite, gauge_sprite_options)

                    local fill_options = {}
                    for key, value in pairs(gauge_sprite_options) do fill_options[key] = value end
                    fill_options.fill = gauge_value / 100
                    hud_draw.sprite(gauge_fill_sprite, fill_options)

                    hud_draw.sprite(gauge_frame_sprite, gauge_sprite_options)
                else
                    -- Keep the gauge visible until all three Neo Classic textures are supplied.
                    hud_draw.rect({
                        x = 0,
                        y = 11 * ref,
                        width = bar_width,
                        height = 10 * ref,
                        color = HUD_COLORS.track,
                        alpha = 0.95,
                        layer = 19,
                    })
                    if gauge_value > 0 then
                        hud_draw.rect({
                            x = 0,
                            y = 11 * ref,
                            width = bar_width * (gauge_value / 100),
                            height = 10 * ref,
                            color = HUD_COLORS.gauge,
                            alpha = 1,
                            layer = 20,
                        })
                    end
                end
            end)

            hud_draw.text(string.format("%.0f%%", gauge_value), {
                width = gauge_percent_width,
                height = bar_height,
                anchor = "center-left",
                size = medium_size,
                color = HUD_COLORS.text,
                font = bold,
                layer = 20,
            })
        end)
    end

    -- LEFT 3: current score. The group defines a local coordinate system for
    -- both text lines while preserving their previous vertical positions.
    local score_y = gauge_y + (display.gauge ~= false and gauge_height or 0) + 10 * ref
    local score_height = 82 * ref
    if display.score ~= false then
        hud_draw.group({
            id = "score_panel",
            x = margin,
            y = score_y,
            width = left_width,
            height = score_height,
            layout = "vertical",
            gap = 0,
            pad_x = pad,
            pad_y = 12 * ref,
        }, function()
            hud_draw.text("CURRENT SCORE", {
                width = "fill",
                height = 24 * ref,
                anchor = "top-left",
                size = 24 * ref,
                color = HUD_COLORS.text,
                font = bold_italic,
                layer = 20,
            })
            hud_draw.text(format_hud_score(game.score or 0), {
                width = "fill",
                height = 48 * ref,
                anchor = "top-left",
                size = 48 * ref,
                color = HUD_COLORS.text,
                font = bold_italic,
                layer = 20,
            })
        end)
    end

    -- RIGHT 2: difficulty-tinted level panel. Its width is derived from the
    -- hud-level.png aspect ratio; only its reference height is specified here.
    if display.level_panel ~= false then
        local level_value = game.has_level and tostring(game.level) or "--"
        local level_panel_options = {
            id = "level_panel",
            frame = level_panel_sprite,
            x = width - margin,
            y = level_y,
            height = level_height,
            anchor = "top-right",
            layout = "horizontal",
            gap = 0,
            pad_x = 12 * ref,
            align = "center",
            frame_color = difficulty_color,
            frame_layer = 18,
            frame_alpha = 1,
        }
        if level_panel_sprite == nil then
            hud_draw.rect({
                id = "level_panel_fallback",
                x = right_x,
                y = level_y,
                width = right_width,
                height = level_height,
                color = HUD_COLORS.panel,
                alpha = 0.66,
                layer = 18,
            })
            hud_draw.rect({
                parent = "level_panel_fallback",
                x = right_width - math.max(2, 3 * ref),
                y = 0,
                width = math.max(2, 3 * ref),
                height = level_height,
                color = difficulty_color,
                alpha = 0.9,
                layer = 19,
            })
            level_panel_options.parent = "level_panel_fallback"
            level_panel_options.x = 0
            level_panel_options.y = 0
            level_panel_options.width = right_width
            level_panel_options.anchor = "top-left"
        end

        hud_draw.group(level_panel_options, function()
            hud_draw.text("LEVEL", {
                width = "50%",
                height = "fill",
                anchor = "center-right",
                size = label_size,
                color = HUD_COLORS.text,
                font = bold_italic,
                layer = 20,
            })
            hud_draw.text(level_value, {
                width = "fill",
                height = "fill",
                anchor = "center-right",
                size = big_size,
                color = HUD_COLORS.text,
                font = bold_italic,
                layer = 20,
            })
        end)
    end

    -- RIGHT 3: maximum-combo panel. The frame keeps its native color; the
    -- width is inferred from hud-max-combo.png rather than hard-coded.
    local max_combo_y = level_y + level_height + 10 * ref
    local max_combo_height = 60 * ref
    if display.combo ~= false then
        local max_combo_panel_options = {
            id = "max_combo_panel",
            frame = max_combo_panel_sprite,
            x = width - margin,
            y = max_combo_y,
            height = max_combo_height,
            anchor = "top-right",
            layout = "vertical",
            gap = 1 * ref,
            pad_x = 12 * ref,
            pad_y = 0 * ref,
            frame_layer = 18,
            frame_alpha = 1,
        }
        if max_combo_panel_sprite == nil then
            hud_draw.rect({
                id = "max_combo_panel_fallback",
                x = right_x,
                y = max_combo_y,
                width = right_width,
                height = max_combo_height,
                color = HUD_COLORS.panel,
                alpha = 0.66,
                layer = 18,
            })
            max_combo_panel_options.parent = "max_combo_panel_fallback"
            max_combo_panel_options.x = 0
            max_combo_panel_options.y = 0
            max_combo_panel_options.width = right_width
            max_combo_panel_options.anchor = "top-left"
        end

        hud_draw.group(max_combo_panel_options, function()
            hud_draw.text("MAX COMBO", {
                width = "fill",
                height = 19 * ref,
                anchor = "top-right",
                size = label_size,
                color = HUD_COLORS.panel,
                font = bold_italic,
                layer = 20,
            })
            hud_draw.text(tostring(math.max(0, tonumber(game.max_combo) or 0)), {
                width = "fill",
                height = 34 * ref,
                anchor = "top-right",
                size = 34 * ref,
                color = HUD_COLORS.text,
                font = bold,
                layer = 20,
            })
        end)
    end

    -- RIGHT 1-3: current rank, accuracy, and remaining time around screen center.
    local info_width = math.min(320 * ref, right_width)
    local info_x = width - margin - info_width
    local info_y = height * 0.43
    local rank_height = 140 * ref
    local grade_panel_scale, grade_panel_color = get_grade_panel_pop_style()
    if display.grade ~= false then
        hud_draw.group({
            id = "rank_panel",
            x = info_x,
            y = info_y,
            width = info_width,
            height = rank_height,
            layout = "vertical",
            gap = 0 * ref,
            pad_x = pad,
            pad_y = 12 * ref,
        }, function()
            hud_draw.text("CURRENT RANK", {
                spacing = "10%",
                x = 52 * ref,
                width = "fill",
                height = 19 * ref,
                anchor = "top-left",
                size = label_size,
                color = HUD_COLORS.text,
                font = bold,
                layer = 20,
            })
            hud_draw.text(game.grade or "--", {
                width = "fill",
                height = 140 * ref,
                anchor = "left-center",
                size = 152 * ref * grade_panel_scale,
                color = grade_panel_color,
                font = grade_panel_pop_font or bold_italic,
                layer = 20,
            })
        end)
    end

    local row_y = info_y + rank_height + 10 * ref
    local row_height = 48 * ref
    if display.accuracy ~= false then
        hud_draw.group({
            id = "accuracy_panel",
            x = info_x,
            y = row_y,
            width = info_width,
            height = row_height,
            layout = "horizontal",
            gap = 12,
            pad_x = 20,
            align = "center",
        }, function()
            hud_draw.text("ACCURACY", {
                spacing = "10%",
                height = "90%",
                anchor = "bottom-left",
                size = label_size,
                color = HUD_COLORS.text,
                font = bold,
                layer = 20,
            })
            hud_draw.text(string.format("%.2f%%", math.max(0, math.min(100, tonumber(game.accuracy) or 0))), {
                height = "100%",
                anchor = "bottom-right",
                size = value_size,
                color = HUD_COLORS.text,
                font = bold_italic,
                layer = 20,
            })
        end)
    end

    if display.duration_panel ~= false then
        local time_y = row_y + row_height + 8 * ref
        local remaining = math.max(0, (tonumber(game.song_length) or 0) - (tonumber(game.time) or 0))
        local remaining_seconds = math.ceil(remaining)
        hud_draw.group({
            id = "remaining_time_panel",
            x = info_x,
            y = time_y,
            width = info_width,
            height = row_height,
            layout = "horizontal",
            gap = 12,
            pad_x = 64 * ref,
            align = "center",
            justify = "end",
        }, function()
            hud_draw.text(tostring(remaining_seconds), {
                height = "fill",
                anchor = "bottom-left",
                size = value_size,
                color = HUD_COLORS.text,
                font = bold_italic,
                layer = 20,
            })
            hud_draw.text("SECONDS", {
                height = "90%",
                anchor = "bottom-right",
                size = label_size,
                color = HUD_COLORS.text,
                font = bold_italic,
                layer = 20,
            })
        end)
    end
end

function M.prepare_gameplay_animation_fonts(use_gameplay_display)
    refresh_display_config()
    local font_display = use_gameplay_display == true and display or resolved_display
    presentation.prepare_fonts(font_display, game.skin_display)
end

function M.prepare_gameplay_intro_resources_step(max_assets)
    refresh_display_config()
    if resolved_display.background_panels == false then return true end
    return background_panels.preload_assets_step(max_assets or 1)
end

function M.gameplay_intro_assets_ready()
    refresh_display_config()
    return resolved_display.background_panels == false or background_panels.are_assets_loaded()
end

function M.gameplay_intro_warmup_ready()
    refresh_display_config()
    return resolved_display.background_panels == false or
        (background_panels.are_assets_loaded() and background_panels.is_prewarm_render_complete())
end


function M.init()
    player_panel_sprite = assets.load("hud-player.png", true, true)
    chart_panel_sprite = assets.load("hud-chart.png", true, true)
    gauge_background_sprite = assets.load("gauge-bg.png", true, true)
    gauge_fill_sprite = assets.load("gauge-fill.png", true, true)
    gauge_frame_sprite = assets.load("gauge-frame.png", true, true)
    level_panel_sprite = assets.load("hud-level.png", true, true)
    max_combo_panel_sprite = assets.load("hud-max-combo.png", true, true)
    superflick_warning_inner_sprite = assets.load("superflick-warning-inner.png", true, true)
    superflick_warning_outer_sprite = assets.load("superflick-warning-outer.png", true, true)

    center_combo_digits_ready = true
    for digit = 0, 9 do
        center_combo_digit_sprites[digit] = assets.load("combo/" .. tostring(digit) .. ".png", true, true)
        if center_combo_digit_sprites[digit] == nil then
            center_combo_digits_ready = false
        end
    end

    -- Rasterize the exact history label so its orange glow mask matches
    -- the displayed PERFECT PLUS text.
    local font_ok, judgement_font = pcall(function()
        return fonts.raster(hud_config.BOLD_FONT, 256, "PERFECT PLUS")
    end)
    if font_ok and judgement_font ~= nil then
        perfect_plus_judgement_font = judgement_font
        local shadow_ok, shadow_font = pcall(function()
            return fonts.shadow(judgement_font, 20, 10)
        end)
        if shadow_ok then
            perfect_plus_judgement_shadow = shadow_font
        end
    end

    -- Default rasterizes its rank-up lettering once, then animates only the
    -- draw size. Do the same for the panel grade so every animation frame does
    -- not ask the font renderer to resolve a new glyph size.
    local grade_font_ok, grade_font = pcall(function()
        return fonts.raster(hud_config.BLACKITALIC_FONT, 256, hud_config.RANK_UP_BLACK_CHARS)
    end)
    if grade_font_ok then
        grade_panel_pop_font = grade_font
    end

    presentation.init()
    feedback.init()
    reset_state()
    print("[skin] scripted UI loaded")
end

function M.on_gameplay_preparing()
    presentation.on_gameplay_preparing()
    hud_fade_elapsed = 0
    hud_fade_alpha = 0
    hud_draw.set_fade_active(true)
end

function M.prepare_gameplay_intro_frame()
    presentation.prepare_intro_frame()
    hud_fade_elapsed = 0
    hud_fade_alpha = 0
    hud_draw.set_fade_active(true)
end

function M.intro_duration()
    return presentation.intro_duration()
end

function M.outro_duration()
    return presentation.outro_duration(is_editor_mode())
end

function M.on_intro_start()
    reset_state()
    hud_fade_elapsed = 0
    hud_fade_alpha = 0
    hud_draw.set_fade_active(true)
    presentation.on_intro_start()
end

function M.on_song_start()
end

function M.on_gameplay_retry()
    reset_state()
    hud_fade_elapsed = 0
    hud_fade_alpha = 0
    hud_draw.set_fade_active(true)
    presentation.on_gameplay_retry()
end

function M.on_hard_gauge_failure()
    presentation.on_hard_gauge_failure()
end

function M.on_outro_start()
    presentation.on_outro_start(is_editor_mode())
end

function M.on_song_end()
end

function M.on_last_playable_tick(clear_type)
    presentation.on_last_playable_tick(clear_type)
end

function M.on_note_hit(note, judgement, offset_ms)
    feedback.on_note_hit(note, judgement, offset_ms)
end

function M.on_note_miss(note, offset_ms)
    feedback.on_note_miss(note, offset_ms)
end

function M.on_combo_change(combo)
    feedback.on_combo_change(combo)
    if (tonumber(combo) or 0) > 0 then
        center_combo_remaining = (hud_config.COMBO_PULSE_TIME or 0) + (hud_config.COMBO_FADE_TIME or 0)
        center_combo_pulse_remaining = hud_config.COMBO_PULSE_TIME or 0
    else
        center_combo_remaining = 0
        center_combo_pulse_remaining = 0
    end
end

function M.update(dt)
    local fade_dt = math.max(0, tonumber(dt) or 0)
    if SUPERFLICK_WARNING_PULSE_PERIOD > 0 then
        superflick_warning_pulse_elapsed =
            (superflick_warning_pulse_elapsed + fade_dt) % SUPERFLICK_WARNING_PULSE_PERIOD
    end
    if background_panels.is_waiting_for_intro() then
        hud_fade_elapsed = 0
        hud_fade_alpha = 0
        hud_draw.set_fade_active(true)
    elseif hud_fade_alpha < 1 then
        hud_fade_elapsed = math.min(hud_config.HUD_FADE_IN_DURATION, hud_fade_elapsed + fade_dt)
        local t = hud_config.HUD_FADE_IN_DURATION > 0 and (hud_fade_elapsed / hud_config.HUD_FADE_IN_DURATION) or 1
        hud_fade_alpha = t * t * (3 - 2 * t)
        if hud_fade_alpha >= 1 then
            hud_draw.set_fade_active(false)
        end
    end
    update_center_judgement_counts()
    center_combo_remaining = math.max(0, center_combo_remaining - fade_dt)
    center_combo_pulse_remaining = math.max(0, center_combo_pulse_remaining - fade_dt)
    update_center_judgement_history(fade_dt)

    refresh_display_config()

    local current_grade = tostring(game.grade or "")
    local grade_pop_just_started = false
    if last_grade_panel == nil then
        last_grade_panel = current_grade
    elseif current_grade ~= last_grade_panel then
        last_grade_panel = current_grade
        if current_grade ~= "" and current_grade ~= "C" and resolved_display.rank_up ~= false then
            grade_panel_pop_elapsed = 0
            grade_panel_pop_active = true
            grade_pop_just_started = true
        end
    end
    if grade_panel_pop_active and not grade_pop_just_started then
        grade_panel_pop_elapsed = math.min(
            GRADE_PANEL_POP_DURATION,
            grade_panel_pop_elapsed + fade_dt)
        if grade_panel_pop_elapsed >= GRADE_PANEL_POP_DURATION then
            grade_panel_pop_active = false
        end
    end

    -- Keep the existing grade/challenge sound event, but do not render its
    -- fullscreen overlay. The grade panel has its own small pop animation.
    presentation.update(dt, rank_sound_display)
    if resolved_display.background ~= false and resolved_display.background_tiles ~= false then
        background.update(dt)
    end
    if resolved_display.background_panels ~= false then
        background_panels.update_presentation(dt)
    end
    feedback.update(dt)
end

local function center_combo_layout(ref, screen_height, pulse)
    local combo_center_y = screen_height * 0.40
    local combo_label_bottom = combo_center_y -
        CENTER_COMBO_DIGIT_HEIGHT * ref * pulse * 0.5 + CENTER_COMBO_LABEL_OVERLAP * ref * pulse
    local combo_label_height = CENTER_COMBO_LABEL_BOX_HEIGHT * ref * pulse
    local judgement_gap = CENTER_COMBO_LABEL_JUDGEMENT_GAP * ref * pulse
    local judgement_sprite_bottom = combo_label_bottom - combo_label_height - judgement_gap

    return combo_center_y, combo_label_bottom, combo_label_height, judgement_sprite_bottom
end

local function center_combo_pulse_scale()
    local duration = hud_config.COMBO_PULSE_TIME or 0
    local target = hud_config.COMBO_PULSE or 1
    if center_combo_pulse_remaining <= 0 or duration <= 0 or target <= 1 then
        return 1
    end

    local t = math.min(1, center_combo_pulse_remaining / duration)
    local eased = t * t * (3 - 2 * t)
    return 1 + (target - 1) * eased
end

local function center_combo_fade_alpha()
    if center_combo_remaining <= 0 then
        return 0
    end

    local pulse_time = hud_config.COMBO_PULSE_TIME or 0
    local fade_time = hud_config.COMBO_FADE_TIME or 0
    if fade_time <= 0 then
        return 1
    end

    local elapsed = pulse_time + fade_time - center_combo_remaining
    if elapsed <= pulse_time then
        return 1
    end

    return math.max(0, 1 - ((elapsed - pulse_time) / fade_time))
end

local function render_center_combo_and_judgements(display)
    local s = screen
    local ref = s.ref_scale or 1
    local center_x = s.width * 0.5
    local combo_visible = display.combo ~= false and
        (tonumber(game.combo) or 0) > 0 and center_combo_remaining > 0
    local combo_pulse = combo_visible and center_combo_pulse_scale() or 1
    local combo_center_y, combo_label_y, combo_label_height =
        center_combo_layout(ref, s.height, combo_pulse)

    if combo_visible then
        local pulse = combo_pulse
        local alpha = center_combo_fade_alpha()
        local combo_text = tostring(math.max(0, math.floor(tonumber(game.combo) or 0)))
        local digit_count = #combo_text
        local digit_width = CENTER_COMBO_DIGIT_WIDTH * ref
        local digit_height = CENTER_COMBO_DIGIT_HEIGHT * ref
        local digit_gap = CENTER_COMBO_DIGIT_GAP * ref
        local step = digit_width + digit_gap
        local total_width = digit_count * digit_width + math.max(0, digit_count - 1) * digit_gap
        local left = center_x - total_width * 0.5

        -- The COMBO label shares the number's pulse and opacity.
        hud_draw.text("COMBO", {
            x = center_x,
            y = combo_label_y,
            width = 220 * ref,
            height = combo_label_height,
            anchor = "bottom-center",
            size = CENTER_COMBO_LABEL_SIZE * ref * pulse,
            spacing = "80%",
            color = "#FFFFFF",
            font = hud_config.BOLD_FONT,
            alpha = alpha,
            layer = 22,
        })

        if center_combo_digits_ready then
            for index = 1, digit_count do
                local digit = tonumber(string.sub(combo_text, index, index))
                local texture = digit ~= nil and center_combo_digit_sprites[digit] or nil
                if texture ~= nil then
                    local base_x = left + (index - 1) * step + digit_width * 0.5
                    local x = center_x + (base_x - center_x) * pulse
                    hud_draw.sprite(texture, {
                        x = x,
                        y = combo_center_y,
                        width = digit_width * pulse,
                        height = digit_height * pulse,
                        anchor = "center",
                        alpha = alpha,
                        layer = 22,
                    })
                end
            end
        else
            hud_draw.text(combo_text, {
                x = center_x,
                y = combo_center_y,
                width = math.max(220 * ref, total_width * pulse),
                height = digit_height * pulse,
                anchor = "center",
                size = 72 * ref * pulse,
                color = "#FFFFFF",
                font = hud_config.BOLD_FONT,
                alpha = alpha,
                layer = 22,
            })
        end
    end

    if display.judgement ~= false then
        local line_gap = CENTER_JUDGEMENT_LINE_GAP * ref
        -- Keep the history below the combo and independent of its pulse.
        local start_y = combo_center_y +
            CENTER_COMBO_DIGIT_HEIGHT * ref * 0.5 + CENTER_JUDGEMENT_HISTORY_OFFSET * ref

        -- Draw older entries first so the newest, still-popping entry is always
        -- composited on top when the lines temporarily overlap.
        for index = #center_judgement_history, 1, -1 do
            local entry = center_judgement_history[index]
            local shadow = nil
            local font = hud_config.BOLD_FONT
            if entry.kind == "perfect_plus" and perfect_plus_judgement_shadow ~= nil then
                font = perfect_plus_judgement_font or font
                shadow = {
                    raster = perfect_plus_judgement_shadow,
                    x = 0,
                    y = 0,
                    color = "#FFA546",
                    alpha = 1,
                }
            end

            hud_draw.text(entry.text, {
                x = center_x,
                y = start_y + entry.slot * line_gap,
                width = 320 * ref,
                height = 28 * ref,
                anchor = "center",
                size = 24 * ref * (entry.scale or 1),
                color = "#FFFFFF",
                font = font,
                alpha = entry.alpha or math.max(0.2, 1 - (index - 1) * 0.2),
                shadow = shadow,
                layer = 21,
            })
        end
    end
end

local function update_live_judgement_sprite_anchor()
    local s = screen
    local ref = s.ref_scale or 1
    local combo_visible = resolved_display.judgement ~= false and
        (tonumber(game.combo) or 0) > 0 and center_combo_remaining > 0
    local pulse = combo_visible and center_combo_pulse_scale() or 1
    local _, _, _, judgement_sprite_bottom = center_combo_layout(ref, s.height, pulse)

    -- The judgement sprite's bottom edge follows the top of the COMBO label,
    -- including the label's own pulse size and the scaled gap below it.
    hud_config.JUDGEMENT_Y = judgement_sprite_bottom
end

local function feedback_render_display(display)
    -- Neo Classic replaces the stock combo digits with its own compact counter.
    -- Keep the stock live judgement sprite enabled alongside the rolling history.
    local copy = {}
    for key, value in pairs(display) do
        copy[key] = value
    end
    copy.combo = false
    return copy
end

function M.render()
    refresh_display_config()
    local measure_skin = skinperf.enabled

    if resolved_display.background ~= false then
        if measure_skin then skinperf.begin(1) end
        background.render(resolved_display)
        if measure_skin then skinperf.stop(1) end
    end

    if resolved_display.background_panels ~= false then
        if measure_skin then skinperf.begin(2) end
        background_panels.render(resolved_display)
        if measure_skin then skinperf.stop(2) end
    end

    presentation.render_stage(resolved_display, hud_draw, measure_skin)


    hidden_rank_overlay_display.top_light = resolved_display.top_light
    presentation.render_rank(hidden_rank_overlay_display, hud_draw, measure_skin)
    presentation.render_clear(resolved_display, hud_draw, measure_skin)
    draw_neo_classic_hud(resolved_display)

    update_live_judgement_sprite_anchor()
    feedback.render(feedback_render_display(resolved_display), hud_draw)
    render_center_combo_and_judgements(resolved_display)
    presentation.render_game_over()
    draw_incoming_superflick_warnings()
end

return M
