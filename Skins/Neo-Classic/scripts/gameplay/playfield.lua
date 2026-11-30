local M = {}
local playfield_config = import("playfieldConfig")

local function get_playfield_animation(section, view)
    local config = playfield_config.get(view or "gameplay")
    local animations = config.animations or {}
    return animations[section] or {}
end

local lane_highlight_animation = get_playfield_animation("laneHighlight")
local LANE_HIGHLIGHT_RELEASE_DURATION = tonumber(lane_highlight_animation.releaseDurationSeconds) or 0.12
local LANE_HIGHLIGHT_ALPHA = tonumber(lane_highlight_animation.alpha) or 1.0
local LANE_HIGHLIGHT_LENGTH_SCALE = 0.50
local LANE_HIGHLIGHT_BLEND = lane_highlight_animation.blend or "add"
local LANE_HIGHLIGHT_TINTS = {
    empty = "#2A4F80",
    perfect_plus = "#FFFFFF",
    perfect = "#FFD84A",
}
local LANE_HIGHLIGHT_EARLY_TINT = "#65B9FF"
local LANE_HIGHLIGHT_LATE_TINT = "#FF91C8"
local lane_highlight_draw_items = {}

local function load_texture(name)
    -- Every Neo-Classic texture is owned by this skin. The third argument
    -- prevents a same-named Default texture from being used as a fallback.
    return assets.load(name, true, true)
end

local textures = {}
local surface_draw_items = {}
local surface_previous_draw_count = 0
local lane_geometry_by_side = { left = {}, right = {} }
local bank_edge_geometries = {}

local function role_component(id, source_role, space, asset, variants, width_only, height_only, layer, size_reference_role, size_reference_note_type)
    local geometry = {
        source = "role",
        role = source_role,
        space = space,
        shape = "quad",
        -- Billboard components rebuild in camera space, but their local U axis
        -- still follows the projected source-note axis during bank transitions.
        rebuild = space == "billboard",
        rotation_mode = space == "billboard" and "follow_lane" or "fixed",
    }
    if width_only then
        -- Keep the source width; the component API derives height from the
        -- selected texture's aspect ratio (including variants).
        geometry.size = { x = 1 }
    elseif height_only then
        -- Keep the selected reference height; derive width from this component's
        -- selected texture aspect ratio (including variants).
        geometry.size = { y = 1 }
    end
    if size_reference_role then
        -- Match the apparent height of another component role at this component's
        -- own depth. Link-tail endpoints use the head from the parent link layout.
        geometry.size_reference = { role = size_reference_role, axis = "y" }
        if size_reference_note_type then
            geometry.size_reference.note_type = size_reference_note_type
        end
    end
    return {
        id = id,
        source_role = source_role,
        space = space,
        asset = asset,
        variants = variants,
        native = true,
        geometry = geometry,
        layer = layer,
    }
end

local function state_variants(multi_asset, miss_asset)
    return {
        { when = { missed = true }, asset = miss_asset },
        { when = { simultaneous = true }, asset = multi_asset },
    }
end

local function link_tail_variants()
    local arrow = textures.arrow_end
    local arrow_multi = textures.arrow_end_multi or arrow
    local arrow_miss = textures.arrow_end_miss or arrow
    return {
        { when = { terminal = true, link_direction = "right", missed = true }, asset = arrow_miss, flip_u = true },
        { when = { terminal = true, link_direction = "left", missed = true }, asset = arrow_miss, flip_u = false },
        { when = { terminal = true, link_direction = "right", simultaneous = true }, asset = arrow_multi, flip_u = true },
        { when = { terminal = true, link_direction = "left", simultaneous = true }, asset = arrow_multi, flip_u = false },
        { when = { terminal = true, link_direction = "right" }, asset = arrow, flip_u = true },
        { when = { terminal = true, link_direction = "left" }, asset = arrow, flip_u = false },
        { when = { terminal = true, missed = true }, asset = arrow_miss },
        { when = { terminal = true, simultaneous = true }, asset = arrow_multi },
        { when = { terminal = true }, asset = arrow },
        { when = { missed = true }, asset = textures.tail_miss },
        { when = { simultaneous = true }, asset = textures.tail_multi },
    }
end

local function terminal_arrow_variants()
    local arrow_multi = textures.arrow_end_multi or textures.arrow_end
    local arrow_miss = textures.arrow_end_miss or textures.arrow_end
    return {
        { when = { link_direction = "right", missed = true }, asset = arrow_miss, flip_u = true },
        { when = { link_direction = "left", missed = true }, asset = arrow_miss, flip_u = false },
        { when = { link_direction = "right", simultaneous = true }, asset = arrow_multi, flip_u = true },
        { when = { link_direction = "left", simultaneous = true }, asset = arrow_multi, flip_u = false },
        { when = { link_direction = "right" }, asset = textures.arrow_end, flip_u = true },
        { when = { link_direction = "left" }, asset = textures.arrow_end, flip_u = false },
        { when = { missed = true }, asset = arrow_miss },
        { when = { simultaneous = true }, asset = arrow_multi },
    }
end

local function create_note_components()
    local head_variants = state_variants(textures.note_multi, textures.note_miss)
    local body_variants = state_variants(textures.body_multi, textures.body_miss)
    local vibrato_variants = state_variants(textures.vibrato_multi, textures.vibrato_miss)
    local endpoint_variants = link_tail_variants()
    local hold_end_variants = {
        { when = { missed = true }, asset = textures.hold_end_miss },
        { when = { simultaneous = true }, asset = textures.hold_end_multi },
    }

    -- Use the engine's direction-aware flick attachment geometry. Neo Classic
    -- places this attachment above the note in the Neo-specific billboard builder,
    -- while retaining Default's left/right orientation and bank-aware projection.
    local flick_indicator = role_component("attachment", "flick_attachment", "billboard", textures.attach_flick, {
        { when = { simultaneous = true }, asset = textures.attach_flick_multi },
    })

    TSC_PLAYFIELD_NOTE_COMPONENTS = {
        tap = {
            role_component("head", "head", "billboard", textures.note_tap, head_variants, true),
        },
        flick = {
            role_component("head", "head", "billboard", textures.note_flick, head_variants, true),
            -- The direction-aware attachment role is positioned above the note
            -- for Neo Classic without changing its authored left/right orientation.
            flick_indicator,
        },
        hold = {
            role_component("head", "head", "billboard", textures.note_long, head_variants, true),
            role_component("body", "body", "lane_surface", textures.body, body_variants),
            role_component("hold_endpoint", "hold_endpoint", "billboard", textures.hold_end, hold_end_variants, false, true, 10, "head"),
        },
        vibrato = {
            -- The engine exposes the vibrato head through its legacy "indicator"
            -- source role; this is the note head itself, not an added indicator.
            role_component("head", "indicator", "billboard", textures.note_vibrato, head_variants, true),
            role_component("body", "body", "lane_surface", textures.vibrato, vibrato_variants),
            -- Use the same billboard size-reference path as hold endpoints.
            -- Vibrato's visible head is exposed by the engine as "indicator".
            role_component("end_cap", "end_cap", "billboard", textures.vibrato_end, nil, false, true, 10, "indicator"),
        },
        link = {
            role_component("head", "head", "billboard", textures.note_long, head_variants, true),
            role_component("body", "body", "lane_surface", textures.body, body_variants),
            role_component("connector", "connector", "lane_surface", textures.body, body_variants),
            role_component("hold_endpoint", "hold_endpoint", "billboard", textures.hold_end, hold_end_variants, false, true, 10, "head"),
            role_component("intermediate_endpoint", "intermediate_endpoint", "lane_surface", textures.tail, state_variants(textures.tail_multi, textures.tail_miss), true, false, 10),
            role_component("terminal_hold_endpoint", "terminal_hold_endpoint", "billboard", textures.hold_end, hold_end_variants, false, true, 10, "head"),
            role_component("terminal_arrow_endpoint", "terminal_arrow_endpoint", "lane_surface", textures.arrow_end, terminal_arrow_variants(), true, false, 10),
            role_component("endpoint", "endpoint", "lane_surface", textures.tail, endpoint_variants, true, false, 10),
        },
        link_tail = {
            role_component("body", "body", "lane_surface", textures.body, body_variants),
            role_component("hold_endpoint", "hold_endpoint", "billboard", textures.hold_end, hold_end_variants, false, true, 10, "head", "link"),
            role_component("intermediate_endpoint", "intermediate_endpoint", "lane_surface", textures.tail, state_variants(textures.tail_multi, textures.tail_miss), true, false, 10),
            role_component("terminal_hold_endpoint", "terminal_hold_endpoint", "billboard", textures.hold_end, hold_end_variants, false, true, 10, "head", "link"),
            role_component("terminal_arrow_endpoint", "terminal_arrow_endpoint", "lane_surface", textures.arrow_end, terminal_arrow_variants(), true, false, 10),
            role_component("endpoint", "endpoint", "lane_surface", textures.tail, endpoint_variants, true, false, 10),
        },
    }
end

local function get_super_flick_state(note)
    local side = tostring(note.side or "")
    local family = tostring(note.family or "outer")
    local use_first_two = (side == "left" and family == "outer") or
        (side == "right" and family == "inner")
    return use_first_two and (1 / 3) or (2 / 3)
end

local function get_super_flick_marker_asset()
    -- Any selected-skin asset can serve as the zero-instance ownership marker.
    -- This keeps the C# scrolling/highlight fallback disabled even if one of the
    -- optional SuperFlick state textures has not been supplied yet.
    return textures.superflick_miss or textures.superflick_inner or textures.superflick_outer or
        textures.note_tap or textures.note_long or textures.note_multi
end

local function mark_super_flick_component(geometry_token, asset, layer)
    if asset == nil then
        return
    end
    draw.sprite_instances(asset, {
        geometry_token = geometry_token,
        instances = {},
        count = 0,
        layer = layer or 0,
    })
end

local function draw_static_super_flick(note, geometry_token, asset)
    local span = note.span
    if asset == nil then
        mark_super_flick_component(geometry_token, get_super_flick_marker_asset(), 1)
        return
    end
    if type(span) ~= "table" then
        mark_super_flick_component(geometry_token, asset, 1)
        return
    end

    local axis_length = math.max(0, tonumber(span.length_pixels) or 0)
    -- draw.sprite_instances applies the local perspective scale on the C# side.
    -- Submit judge-plane reference dimensions here rather than already-projected
    -- dimensions, otherwise SuperFlick width would be perspective-scaled twice.
    local center_scale = math.max(0.05, tonumber(span.center_scale) or 1)
    local reference_axis_length = axis_length / center_scale
    local width = reference_axis_length * (2 / 3)
    local aspect = tonumber(asset.width) and tonumber(asset.height) and
        (asset.width / math.max(1, asset.height)) or 0
    if width < 1 or aspect <= 0 then
        mark_super_flick_component(geometry_token, asset, 1)
        return
    end

    local instance = {
        u = get_super_flick_state(note),
        width = width,
        height = width / aspect,
        min_width = 4,
        min_height = 3,
        alpha = math.min(1, math.max(0, tonumber(span.bank_opacity) or 1)),
        flip_x = false,
        flip_y = false,
        rotation_degrees = 0,
    }
    draw.sprite_instances(asset, {
        geometry_token = geometry_token,
        instances = { instance },
        count = 1,
        layer = 1,
    })
end

local function suppress_super_flick_highlight(geometry_token, asset)
    mark_super_flick_component(geometry_token, asset or get_super_flick_marker_asset(), 0)
end

function M.init()
    textures.note_tap = load_texture("note-tap.png")
    textures.note_long = load_texture("note-long.png")
    textures.note_multi = load_texture("note-multi.png")
    textures.note_flick = load_texture("note-flick.png")
    textures.note_vibrato = load_texture("note-vibrato.png")
    textures.note_miss = load_texture("note-miss.png")

    textures.body = load_texture("body.png")
    textures.body_multi = load_texture("body-multi.png")
    textures.body_miss = load_texture("body-miss.png")
    textures.tail = load_texture("tail.png")
    textures.tail_multi = load_texture("tail-multi.png")
    textures.tail_miss = load_texture("tail-miss.png")
    textures.hold_end = load_texture("hold-end.png")
    textures.hold_end_multi = load_texture("hold-end-multi.png") or textures.hold_end
    textures.hold_end_miss = load_texture("hold-end-miss.png") or textures.hold_end
    textures.arrow_end = load_texture("arrow-end.png")
    textures.arrow_end_multi = load_texture("arrow-end-multi.png")
    textures.arrow_end_miss = load_texture("arrow-end-miss.png")

    textures.vibrato = load_texture("vibrato.png")
    textures.vibrato_multi = load_texture("vibrato-multi.png")
    textures.vibrato_miss = load_texture("vibrato-miss.png")
    textures.vibrato_end = load_texture("vibrato-end.png")

    textures.superflick_outer = load_texture("superflick-outer.png")
    textures.superflick_inner = load_texture("superflick-inner.png")
    textures.superflick_miss = load_texture("superflick-miss.png")
    textures.superflick_arrow_outer = load_texture("superflick-arrow-outer.png")
    textures.superflick_arrow_inner = load_texture("superflick-arrow-inner.png")

    textures.attach_flick = load_texture("attach-flick.png")
    textures.attach_flick_multi = load_texture("attach-flick-multi.png")

    -- Lane artwork belongs to Neo-Classic. Judge artwork may fall back to
    -- Default because Neo-Classic does not define a separate judge texture.
    textures.lane = load_texture("lane.png")
    -- Reuse Default's shared lane-highlight texture when Neo Classic does not
    -- provide its own copy. The renderer applies Neo Classic's light-blue tint.
    textures.lane_highlight = assets.load("lane-highlight.png")
    -- PERFECT+ uses a dedicated highlight texture; fall back to the standard
    -- lane highlight if the selected skin/Default does not provide it.
    textures.lane_highlight_plus = assets.load("lane-highlight-plus.png") or textures.lane_highlight
    textures.judge = assets.load("judge.png")

    create_note_components()
end

local function render_super_flick_arrows(note, geometry_token, span, bar_asset)
    local family = tostring(note.family or "outer")
    local asset = family == "inner"
        and textures.superflick_arrow_inner
        or textures.superflick_arrow_outer
    if asset == nil or type(span) ~= "table" then
        return
    end

    local axis_length = math.max(0, tonumber(span.length_pixels) or 0)
    local center_scale = math.max(0.05, tonumber(span.center_scale) or 1)
    local bar_aspect = bar_asset ~= nil
        and (bar_asset.width / math.max(1, bar_asset.height)) or 0
    local arrow_aspect = asset.width / math.max(1, asset.height)
    if axis_length < 1 or bar_aspect <= 0 or arrow_aspect <= 0 then
        return
    end

    local bar_width = (axis_length / center_scale) * (2 / 3)
    local bar_height = bar_width / bar_aspect
    local arrow_width = bar_width / 5
    local arrow_height = arrow_width / arrow_aspect
    local offset_normal = ((bar_height + arrow_height) * 0.5 + bar_width * 0.025) * center_scale
    -- These indicators are aligned to the bank's local surface-across axis,
    -- and their direction is defined by the SuperFlick family itself: outer
    -- points outward, inner points inward. Do not use direction_sign here;
    -- that sign is for arrows scrolling along the full left-to-right span.
    local flip_x = family == "outer"
    -- The strip itself covers two tracks. Match its assigned half of the bank:
    -- outer/inner placement is mirrored by source side, just like the strip's
    -- center in get_super_flick_state(). Keep three indicators, evenly spaced
    -- across the two-track span: one at each track center and one between them.
    local center_u = get_super_flick_state(note)
    local track_offset = 1 / 6

    local instances = {
        {
            u = center_u - track_offset,
            width = arrow_width,
            height = arrow_height,
            min_width = 2,
            min_height = 2,
            offset_normal = offset_normal,
            axis = "surface_across",
            flip_x = flip_x,
        },
        {
            u = center_u,
            width = arrow_width,
            height = arrow_height,
            min_width = 2,
            min_height = 2,
            offset_normal = offset_normal,
            axis = "surface_across",
            flip_x = flip_x,
        },
        {
            u = center_u + track_offset,
            width = arrow_width,
            height = arrow_height,
            min_width = 2,
            min_height = 2,
            offset_normal = offset_normal,
            axis = "surface_across",
            flip_x = flip_x,
        },
    }
    draw.sprite_instances(asset, {
        geometry_token = geometry_token,
        instances = instances,
        count = #instances,
        layer = 2,
    })
end

local function render_super_flick_strip(note, geometry_token)
    local family = tostring(note.family or "outer")
    local asset
    if note.missed == true then
        asset = textures.superflick_miss
    elseif family == "inner" then
        asset = textures.superflick_inner
    else
        asset = textures.superflick_outer
    end
    draw_static_super_flick(note, geometry_token, asset)
    render_super_flick_arrows(note, geometry_token, note.span, asset)
end

local function render_super_flick_highlight(note, geometry_token)
    local asset = textures.superflick_miss or textures.superflick_inner or textures.superflick_outer
    suppress_super_flick_highlight(geometry_token, asset)
end

local function reset_lane_geometry_lists()
    for _, list in pairs(lane_geometry_by_side) do
        for index = #list, 1, -1 do
            list[index] = nil
        end
    end
    for index = #bank_edge_geometries, 1, -1 do
        bank_edge_geometries[index] = nil
    end
end

local function queue_surface(asset, geometry, color, alpha, layer, scale_x, offset_x, blend, respect_geometry_opacity)
    local draw_index = surface_previous_draw_count + 1
    local item = surface_draw_items[draw_index]
    if item == nil then
        item = { options = {} }
        surface_draw_items[draw_index] = item
    end
    local options = item.options
    item.asset = asset
    options.geometry = geometry
    options.color = color
    options.alpha = alpha
    options.layer = layer
    options.scale_x = scale_x
    options.scale_y = 1
    options.offset_x = offset_x
    options.offset_y = 0
    options.anchor_x = 0.5
    options.anchor_y = 0.5
    options.blend = blend or "normal"
    options.respect_geometry_opacity = respect_geometry_opacity ~= false
    surface_previous_draw_count = draw_index
end

function M.render_playfield(frame)
    reset_lane_geometry_lists()
    surface_previous_draw_count = 0
    local replace_surfaces = false

    if textures.lane ~= nil then
        for index = 1, frame.geometry_count do
            local geometry = frame.geometry[index]
            if geometry.role == "lane" then
                local side = tostring(geometry.side or "")
                local list = lane_geometry_by_side[side]
                if list ~= nil then
                    list[#list + 1] = geometry
                end
            elseif geometry.role == "bank_edge" then
                bank_edge_geometries[#bank_edge_geometries + 1] = geometry
            end
        end

        local left_tracks = lane_geometry_by_side.left
        local right_tracks = lane_geometry_by_side.right
        table.sort(left_tracks, function(a, b) return a.center < b.center end)
        table.sort(right_tracks, function(a, b) return a.center < b.center end)

        local function draw_side_tracks(tracks)
            for index = 1, #tracks do
                local geometry = tracks[index]
                -- The lane geometry opacity distinguishes active columns (1.0)
                -- from decorative inactive columns. Apply the requested final
                -- opacity directly instead of multiplying by the geometry value.
                local is_active = (tonumber(geometry.opacity) or 1) >= 0.999
                local track_opacity = is_active and 0.70 or 0.10

                -- A 5% gap between 95%-width black track surfaces leaves room
                -- for one exact-width separator at every track boundary.
                queue_surface(textures.lane, geometry, "#000000", track_opacity, 0, 0.95, 0, "normal", false)
                if index < #tracks then
                    queue_surface(textures.lane, geometry, "#FFFF00", 0.50, 1, 0.05, 0.5, "add", false)
                end
            end
        end

        draw_side_tracks(left_tracks)
        draw_side_tracks(right_tracks)

        -- When the left and right sides touch, keep the center seam consistent
        -- with every other track boundary. Do not draw a floating separator when
        -- the editor's configured side gap is present.
        local left_inner = left_tracks[#left_tracks]
        local right_inner = right_tracks[1]
        if left_inner ~= nil and right_inner ~= nil then
            local left_edge = left_inner.center + left_inner.half_width
            local right_edge = right_inner.center - right_inner.half_width
            local center_gap = right_edge - left_edge
            local join_tolerance = math.min(left_inner.half_width, right_inner.half_width) * 0.1
            if math.abs(center_gap) <= join_tolerance then
                queue_surface(textures.lane, left_inner, "#FFFF00", 0.50, 1, 0.05, 0.5, "add", false)
            end
        end

        -- The C# surface provider supplies these only in compact mode, using
        -- neutral bank geometry so SuperFlick orbit/hinge transitions cannot
        -- move the decorative outer edge.
        for index = 1, #bank_edge_geometries do
            queue_surface(textures.lane, bank_edge_geometries[index], "#FFFF00", 1, 1, 1, 0, "normal", false)
        end

        if surface_previous_draw_count > 0 then
            draw.quad3d_batch(surface_draw_items, surface_previous_draw_count)
            for index = 1, surface_previous_draw_count do
                surface_draw_items[index].options.geometry = nil
            end
            replace_surfaces = true
            surface_previous_draw_count = 0
        end
    end

    -- Judge segments use the projected lane plane. Each segment spans exactly
    -- one lane pitch: adjacent segments meet edge-to-edge without overlapping,
    -- while still covering the separator between the 95%-width track surfaces.
    local judge_texture = textures.judge
    local judge_aspect = judge_texture ~= nil
        and (judge_texture.height / math.max(1, judge_texture.width)) or 0.02
    for index = 1, frame.lane_count do
        local lane = frame.lanes[index]
        if lane.active then
            local judge = lane.judge
            local width = math.max(0, tonumber(lane.width) or 0)
            draw.lane_quad(judge_texture, {
                anchor = judge,
                x = lane.x,
                y = 0,
                width = width,
                height = width * judge_aspect,
                space = "lane_surface",
                alpha = (judge.opacity or 1) * (judge.judge_opacity or 1),
                color = "#FFFFFF",
                layer = 2,
            })
        end
    end

    return {
        replace_surfaces = replace_surfaces,
        replace_lane_lines = true,
        replace_judgement_line = true,
    }
end

local function clamp01(value)
    return math.max(0, math.min(1, tonumber(value) or 0))
end

function M.render_lane_highlights(frame)
    local skin_display = game.skin_display
    if skin_display ~= nil and skin_display:Get("lane_touch_highlight") == false then
        -- This skin owns the renderer even when the effect is disabled, so the
        -- native rising-highlight fallback must remain suppressed.
        return true
    end

    local items = lane_highlight_draw_items
    local draw_count = 0
    for index = 1, frame.geometry_count do
        local geometry = frame.geometry[index]
        if geometry.role == "lane_highlight" then
            local scale_y = 0
            local should_draw = false
            if geometry.held then
                scale_y = LANE_HIGHLIGHT_LENGTH_SCALE
                should_draw = true
            elseif geometry.released_at >= 0 then
                -- Keep the judgement-line edge fixed and collapse the texture
                -- vertically toward it after the physical/autoplay press ends.
                local elapsed = math.max(0, (frame.real_time or frame.time) - geometry.released_at)
                local progress = clamp01(elapsed / math.max(0.001, LANE_HIGHLIGHT_RELEASE_DURATION))
                scale_y = LANE_HIGHLIGHT_LENGTH_SCALE * (1 - progress)
                should_draw = scale_y > 0.001
            end

            if should_draw then
                draw_count = draw_count + 1
                local item = items[draw_count]
                if item == nil then
                    item = { options = {} }
                    items[draw_count] = item
                end
                local options = item.options
                options.geometry = geometry
                options.alpha = LANE_HIGHLIGHT_ALPHA
                local judgement = tostring(geometry.judgement or "empty"):lower()
                item.asset = judgement == "perfect_plus"
                    and (textures.lane_highlight_plus or textures.lane_highlight)
                    or textures.lane_highlight
                local blend = LANE_HIGHLIGHT_BLEND
                if judgement == "good" or judgement == "miss" then
                    local offset_ms = tonumber(geometry.judgement_offset_ms) or 0
                    options.color = offset_ms < 0
                        and LANE_HIGHLIGHT_EARLY_TINT
                        or LANE_HIGHLIGHT_LATE_TINT
                    blend = "normal"
                else
                    options.color = LANE_HIGHLIGHT_TINTS[judgement] or LANE_HIGHLIGHT_TINTS.empty
                end
                options.layer = 0
                options.blend = blend
                options.scale_x = 1
                options.scale_y = scale_y
                options.anchor_x = 0.5
                -- Pin the texture's near/post-judgement edge (V=1) to the
                -- actual judgement line. Its opposite edge then extends only
                -- toward the far end, and release scaling collapses that far
                -- edge back to the judgement line instead of growing past it.
                local judge_line_anchor_y = tonumber(geometry.judge_line_anchor_y) or 1.0
                options.anchor_y = 1
                options.offset_x = 0
                options.offset_y = judge_line_anchor_y - 1.0
                -- Use the requested track-relative length instead of fitting
                -- the texture's native aspect ratio to the lane surface.
                options.preserve_aspect_ratio = false
                options.respect_geometry_opacity = true
            end
        end
    end

    if draw_count > 0 then
        draw.quad3d_batch(items, draw_count)
        for index = 1, draw_count do
            items[index].options.geometry = nil
        end
    end
    return true
end

function M.render_transition_flashes(frame)
    return false
end

function M.render_notes(frame)
    if frame.native_renderer_ready ~= true then
        error("Neo-Classic requires the native note component renderer")
    end

    for note_index = 1, frame.note_count do
        local note = frame.notes[note_index]
        if note.type == "super_flick" then
            local geometry = note.geometry or {}
            local geometry_roles = note.geometry_roles or {}
            for geometry_index = 1, #geometry do
                local role = geometry_roles[geometry_index]
                local geometry_token = geometry[geometry_index]
                if role == "strip" then
                    render_super_flick_strip(note, geometry_token)
                elseif role == "highlight" then
                    render_super_flick_highlight(note, geometry_token)
                end
            end
        end
    end

    -- Warning HUD is drawn by gameplay/hud.lua during BuildDrawCommands().
    -- render_notes() runs after that command list has already been captured.

    -- Warning-only frames can call this callback while every note component is
    -- fully native. Do not request replacement of native note geometry unless
    -- the frame actually contains Lua-rendered notes.
    return frame.note_count > 0
end

function M.reset()
end

return M
