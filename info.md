hi hello for bugs and feedbacks ping me (@phogis)

# 0.0.75

### added SELECT tool shortcuts

default keybinds:

- select all: ctrl+a
- X selected, Y all: shift+a
- X all, Y above/below: alt+a
- X selected, Y above/below: shift+alt+a

actions with specific X/Y modifier uses click+drag to define the selected X range, while Y (above/below) uses the vertical drag position relative to the shown cyan line

### added select-lock (keybind only)

default keybind: ctrl+shift

ctrl+shift+click to start the rectangle selection. you can do other mouse actions while in this mode. apply the selection by doing ctrl+shift+click again, or cancel by pressing the configured cancel key (esc default)

### other changes

- adjusted default panel animations to slightly align more with tst
- panel note duration no longer defines the animation duration in the default skin, the note duration now only serves as an editor marker. you can still make it use the note duration in a custom skin if you want, i guess

# 0.0.74

- added an option to copy panel animations from other difficulties
- fixed panel animations from not being refreshed after doing some actions
- fixed keybinds to also work for panel animation controls

# 0.0.73

- added GPU YUV video playback using shader in favor of CPU YUV->RGBA conversion
- added frame rate and resolution options for video import

# 0.0.72

- added full tsts send for lan test as required by tstr 1.2.0. use legacy mode for lan testing on 1.1.0
- added song background video support and the option for preview visualizer to use the video clip

# 0.0.71

- added note-driven pattern to tempo generator
- added total combo for the intended route in stats tab
- changed SNAP NOTES to also snap hold-end

# 0.0.70

- reworked new chart creation flow
- added blend modes and color selection to preview visualizer
- changed 2K SuperFlick to be open-start (eg. 1K->2K also work as 3K->2K on the same tick)
- changed SuperFlick to have fixed track placement and reserve all tracks on its bank
- other fixes

# 0.0.69

- added song preview and sc passcode to lan test metadata
- fixed editor level estimator. you can now view the estimated level in the level label again
- fixed editor export flow from automatically marking the editor state as saved

# 0.0.68

- added dedicated skin error log
- fixed song metadata loading for gameplay

# 0.0.67

- updated the updater

# 0.0.66

- i forgot to push the skin lmao

# 0.0.65

- added Neo-Classic skin
- expanded skin api (not fully documented but ig the demo skins are enough to get the idea)
- fixed font sizing
- a lot of other fixes i forgot

# 0.0.64

- added note style setting example
- added native rendering path for skins
- other stuff

# 0.0.63

- added manual update check in the settings

# 0.0.62

- added image pulse option to preview visualizer
- optimized editor performance: opening the info overlay shouldnt lag now because it no longer updates the intended combo prediction on every frame. snapshots no longer perform a full rebuild of the chart, so no more hitch after every single edit
- other stuff

# 0.0.61

- added preview visualizer video exporter

# 0.0.60

- excluded my skinSettings.json from the update. oops

# 0.0.59

- added skin settings for the default skin to toggle playfield ui elements
- fixed scoring for same-tick notes at bank switch (should fix editor scoring to actually reach 11M)

# 0.0.58

- added graphics API switch to the settings (OpenGL/Vulkan/D3D12)
- changed level predictor to display one decimal place (prediction is unchanged)
- changed some borderless window behaviors. now it should properly display overlays and dont have 1px gap on the right
- other fixes

# 0.0.57

- added level predictor (shows in song select for unset levels and in chart editor level label)
- fixes and adjustments to the skin

# 0.0.56

- added crash recovery
- changed radar axes to represent more of the pattern difficulty instead of combo
- recalibrated radar weight
- added video and glsl shader support for skin
- reworked renderConfig / editorRenderConfig into a shared playfieldConfig. you can use custom texture names now
- adjusted default skin

# 0.0.55

- added difficulty radar and combo distribution overlay to song select
- adjusted score distribution and changed accuracy calculation, along with score versioning so incompatible scores dont get mixed with the new system

# 0.0.54

- added hover preview of the note when arming a note placement tool
- added hover text overlay when connector tool is active
- fixed perspective scale on hover highlights
- fixed gameplay from ending too early
- changed default panel duration for placement to 6 ticks and make duration 6 animations open-ended
- changed superflick 60/70 to be atomic switches if they are put at the same tick on both sides
- some adjustments to the link id pair assignment and validation
- other fixes

# 0.0.53

- reworked updater flow. nothing new other than that, this only serves as a bridge + test update i guess

# 0.0.52

- actually whitelisted the songs/README.txt file for updates, oops. you can read it from the folder now

# 0.0.51

- reworked music preview editor
- some significant performance fixes. song select and chart editor should have much less stuttering now
- added readme on how to properly insert songs into song select in case anyone doesnt know how. go read it i guess (songs/README.txt)

# 0.0.49

- added combo distribution to the chart stats tab and adjusted the note counters to count each bank separately
- changed music preview playback in the editor to loop
- changed music preview end time to automatically get adjusted by 10s when the start time input value is higher than the end, instead of blocking the input
- changed music preview to automatically stop when the song info menu is closed
- fixed panel and metronome popups to be drawn below the song info menu
- fixed text overflow in the music preview editor
- reworked scrolling to use a shared smooth scroll controller
- optimized main menu info page loading
- removed minimal pack from release

# 0.0.41

- added BBCode support. right click on text fields to show the options
- some fixes to the fallback layout

# 0.0.40

- made the skin modular and some adjustments to the default skin
- added unsaved changes warning when exiting from window x button
- fixed loading ares chart from marking the save state as dirty
- fixed hitbox bleed on horizontal link end
- fixed merging horizontal link end from giving extra 12 ticks duration

# 0.0.34

- added music volume baker to the media tab in editor
- added custom segment for local test
- added empty cell hover marker and yellow marker when hovering over a note
- fixed selection highlights from disappearing when getting closer to the camera
- made selection highlights use two rectangles in 3d view
- improved selection/placement hit
- fixed marker perspective scale in 3d view
- other fixes

# 0.0.30

- added note groups
- optimized multi-select highlight rendering
- improved panel animation track controls to be more consistent
- other fixes 

# 0.0.24

- added note attr overlay toggle
- link ids now check for possible gear combinations
- expanded superflick editor hit area across bank width
- other fixes

# 0.0.23

- fixed merging midpoint linkTail to also merge the next tail
- made link id pairs route-aware and can be reused by mutually exclusive banks on the same side
- changing initial gear now immediately refreshes the route
- fix autoplay hitsound mixing

# 0.0.22

- added adb option for local testing
- prevent text inputs from triggering other keybinds
- delete note keybind takes priority over cancel actions if bound to the same key
 
# 0.0.21

- fixed duplicate extension when saving a difficulty that doesnt already exist
- added a confirmation popup to create a new difficulty file immediately to make it extra obvious
- other bug fixes

# 0.0.20

- added LAN testing
- fixed LINK VOLUME setting to only apply to linkTails
- added INITIAL CHART BPM to the info menu to control tick 0 tempo event
- prevent placeholder difficulty charts from being included in exports
- add text wrapping to info menu text fields

# 0.0.14

## editor

- fixed ambiguous link attr reuse when a new linkTail occurs at the previous link’s duration end tick
- fixed a crash when using connector tool over empty grids
- fixed repeated webp album load failures in song select when ffmpeg is missing

# 0.0.13

i think im gonna use this menu for changelog so uhh

## editor

- wired the editor interface to skin (chartEditorInterface.lua)
- added metronome
- added gameplay preview mode (defaults to F3)
- added DELETE FAMILY keybind to delete an entire link chain and long note instead of splitting (defaults to shift+del)
- added HOLD TO DELETE CLICKED NOTES (defaults to holding ctrl). can work together with DELETE FAMILY (ctrl+shift+click)
- added CONNECTOR HORIZONTAL-FIRST MODIFIER (defaults to holding left alt). can work together with HOLD TO CONNECT (alt+shift+click)
- other stuff i forgot

## settings

- reorganized settings to different tabs

## others

- bundles put under the /songs/ directory will be automatically extracted and the original archive is deleted to save space. keep your bundles somewhere else if you want to keep them as bundles
- cleaned up stale bundle caches without having to restart