-- Neo-Classic uses its own looping video in place of the scrolling star layers.
-- The surrounding crowd, stage-window, and floor effects match the shared
-- Default background so those presentation options remain available.

local background_video = nil
local stage_window = nil
local gradient = nil

local black_background_options = {
    x = 0, y = 0, width = 0, height = 0,
    anchor = "top-left",
    color = "#000000",
    layer = -1001,
}

local video_background_options = {
    x = 0, y = 0, width = 0, height = 0,
    anchor = "top-left",
    layer = -1000,
    alpha = 1.0,
    blend = "normal",
}

local song_video_background_options = {
    x = 0, y = 0, width = 0, height = 0,
    anchor = "top-left",
    layer = -1000,
    alpha = 1.0,
    blend = "normal",
}

local stage_window_draw_options = {
    x = 0, y = 0, width = 0, height = 0,
    anchor = "top-left",
    layer = -950,
}

local shadow_rect_options = {
    x = 0, y = 0, width = 0, height = 0,
    anchor = "bottom-left",
    layer = -900,
    color = "#000000",
}

local shadow_gradient_options = {
    x = 0, y = 0, width = 0, height = 0,
    anchor = "bottom-left",
    color = "#000000",
    layer = -900,
}

local sparkle_draw_options = {
    -- Use the shared procedural crowd baker rather than adding per-particle
    -- work to the gameplay render loop.
    bake_mode = "crowd_layers",
    bake_width = 1280,
    bake_height = 720,
    layer_count = 8,
    seed = 0.0,
    screen_space = true,
    x = 0, y = 0, width = 0, height = 0,
    layer = -800,
    anchor = "bottom",
    rotation_x = -20,
    blend = "normal",
}

local bottom_gradient_options = {
    x = 0, y = 0, width = 0, height = 0,
    color = "#000000",
    anchor = "bottom-left",
    layer = -20,
}

local top_gradient_options = {
    x = 0, y = 0, width = 0, height = 0,
    color = "#000000",
    anchor = "bottom-left",
    layer = -20,
}

local function init()
    -- Keep the video lookup exclusive to Neo-Classic. It replaces the
    -- scrolling star layers and must not silently use another skin's video.
    background_video = assets.load("videos/rings.mp4", true, true)

    -- These decorative assets are shared with the Default skin when Neo-Classic
    -- does not provide its own copies.
    stage_window = assets.load("stage-window.png")
    gradient = assets.load("gradient.png")
end

init()

local function update(_dt)
    -- Skin video playback is advanced by the shared asset store.
end

local function render(display)
    display = display or {}

    local song_video = game.background_video
    local screen_width = tonumber(screen.width) or 0
    local screen_height = tonumber(screen.height) or 0
    if song_video ~= nil then
        -- Song video replaces the entire skin background. Character panels and
        -- stage lights are drawn by the separate panel module after this module.
        if screen_width > 0 and screen_height > 0 then
            song_video_background_options.width = screen_width
            song_video_background_options.height = screen_height
            draw.sprite(song_video, song_video_background_options)
        end
        return
    end

    local draw_video = display.background_tiles ~= false
    local draw_stage_window = display.background_stage_window ~= false
    local draw_shadow = display.background_shadow ~= false
    local draw_shadow_gradient = display.background_shadow_gradient ~= false
    local draw_crowds = display.background_sparkles ~= false
    local draw_bottom_gradient = display.background_bottom_gradient ~= false
    local draw_top_gradient = display.background_top_gradient ~= false

    if screen_width <= 0 or screen_height <= 0 then
        return
    end

    if draw_video then
        -- Keep a deterministic black background when the optional video file
        -- is missing, and otherwise fill the screen with the looping video.
        black_background_options.width = screen_width
        black_background_options.height = screen_height
        draw.rect(black_background_options)

        if background_video ~= nil then
            video_background_options.width = screen_width
            video_background_options.height = screen_height
            draw.sprite(background_video, video_background_options)
        end
    end

    if draw_stage_window and stage_window ~= nil then
        stage_window_draw_options.width = screen_width
        stage_window_draw_options.height = screen_height
        draw.sprite(stage_window, stage_window_draw_options)
    end

    if draw_shadow then
        shadow_rect_options.x = 0
        shadow_rect_options.y = screen_height
        shadow_rect_options.width = screen_width
        shadow_rect_options.height = screen_height * 0.35
        draw.rect(shadow_rect_options)
    end

    if draw_shadow_gradient and gradient ~= nil then
        shadow_gradient_options.y = screen_height * 0.65
        shadow_gradient_options.width = screen_width
        shadow_gradient_options.height = screen_height * 0.4
        draw.sprite(gradient, shadow_gradient_options)
    end

    if draw_crowds then
        sparkle_draw_options.x = screen_width * 0.5
        sparkle_draw_options.y = screen_height
        sparkle_draw_options.width = screen_width * 1.2
        sparkle_draw_options.height = screen_height * 0.3
        draw.sparkles(sparkle_draw_options)
    end

    if draw_bottom_gradient and gradient ~= nil then
        bottom_gradient_options.y = screen_height
        bottom_gradient_options.width = screen_width
        bottom_gradient_options.height = screen_height * 0.2
        draw.sprite(gradient, bottom_gradient_options)
    end

    if draw_top_gradient and gradient ~= nil then
        top_gradient_options.y = 0
        top_gradient_options.width = screen_width
        top_gradient_options.height = screen_height * 0.2
        draw.sprite(gradient, top_gradient_options)
    end
end

return {
    init = init,
    update = update,
    render = render,
}
