<p align="center"><b>Built with Claude (Anthropic) and Codex (OpenAI)</b></p>

# Frame Warp for SPT (FrameWarpSpt 0.7.0, test build)

![A tester's message: "Before I crash for the night, I think Framewarp is genuinely a game changer. Like, release yesterday kinda game changer"](release/docs/tester-quote.png)

So here it is. It's still a bit buggy.

Frame Warp for offline SPT Tarkov. It re-aims what you see to where your mouse is right now, so turning the camera feels quicker and looks smoother.

**This is an early test build.** It has been run on three PCs: mostly on an RTX 5080 (SPT 4.1.6, Tarkov 0.16.9.5, DLSS on, borderless 4K), by one tester on an RTX 3080 at 1440p, and on one GTX PC with the built-in warp. Expect rough edges. Please report what you see.

## What it is

It is a BepInEx plugin that uses NVIDIA's Frame Warp (the Reflex 2 technology from THE FINALS). It has two modes. Pick one in the menu under Frame Warp / Mode.

- **Extra frames** (the default). Between the game's own frames it shows extra pictures, each re-aimed to your newest mouse position. Lowest delay and smoothest turning, most of all at low fps (30 to 90). It costs some real fps and can show more visual errors.
- **Single warp.** Each game frame is re-aimed once, just before it is shown. Your fps stays the same, turning answers the mouse sooner (a few milliseconds less than with Extra frames), and it has the fewest visual errors. It also works next to NVIDIA Smooth Motion or Lossless Scaling. To use it: F12, Frame Warp, Mode, Single warp.

Which one? Start with Extra frames. If it costs too much fps, shows errors that bother you, or you use a frame generation tool, switch to Single warp. Above about 100 game fps there is little room between game frames, so Extra frames adds few pictures there.

Only your view gets extra frames. Enemies, animations and effects still update at the game's own frame rate.

To see the idea in motion, watch NVIDIA's own explanation: [NVIDIA Reflex 2 with Frame Warp | THE FINALS](https://www.youtube.com/watch?v=MgPuOIZqJjI). That video is NVIDIA's and shows their game, not this mod. This mod is not made or endorsed by NVIDIA, and it will not look exactly like their showcase.

## Read this first

- **Offline SPT only. Never use it on live Tarkov.** It changes how the game draws its picture and reads the mouse from a helper program (`lateinput_helper.exe`).
- Do not combine Extra frames with DLSS Frame Generation, FSR frame generation, NVIDIA Smooth Motion or Lossless Scaling. Stay on Single warp for those (not tested in a raid yet).
- Leave Tarkov's own Reflex setting on **Off**. It has only been tested that way.
- Extra frames needs **borderless or windowed**. In exclusive fullscreen no extra frames are shown.
- This build has only run on the three PCs named at the top.

## What you need

- SPT 4.1.x (Tarkov 0.16.9.5) that already starts and plays.
- An NVIDIA RTX graphics card for NVIDIA's own Frame Warp. It has run on RTX 30 and RTX 50 series cards; other RTX generations are not tested. On GTX, AMD and Intel cards the mod uses its own built-in warp, which needs no NVIDIA file; it has run in raids on the test PC (an RTX card with Warp engine set to BuiltIn) and looked close to NVIDIA's warp there, and it has run on one GTX PC, but it has never been run on a real AMD or Intel card. On the built-in warp the movement warp is off unless you switch on Also on the built-in warp.
- NVIDIA's file `nvngx_latewarp.dll`. **It is not in this zip, on purpose.** It belongs to NVIDIA, and NVIDIA has not given anyone the right to hand it out. Each player fetches their own copy from their own Steam account (next section). Please do not pass it around.

## Step 1: get nvngx_latewarp.dll

The file comes from the free Steam game THE FINALS. You do not need to install the game. Only this one small file (under 1 MB) is downloaded.

**The easy way:** unzip this package into your SPT folder first, then double-click `setup\get-framewarp-runtime.cmd`. It finds your SPT folder (and refuses a live Tarkov install). If THE FINALS is already installed, it copies the file from there. Otherwise it offers to install DepotDownloader, shows a QR code for you to scan with the Steam phone app, downloads only that file, checks that NVIDIA signed it, and copies it into both places listed in Step 2. Its checking and copying have been run for real. Its Steam download step has not, so if that part fails, use the steps below.

If Steam refuses the download, press Play Game on THE FINALS' Steam page once (you can cancel the install) so the game is in your library, then run it again.

**By hand:** install DepotDownloader once, then in a new PowerShell window:

```powershell
winget install SteamRE.DepotDownloader
Set-Content filelist.txt 'regex:(?i)(^|/)nvngx_latewarp\.dll$' -Encoding ASCII
DepotDownloader -app 2073850 -qr -filelist filelist.txt -dir finals
```

(Run the last line in a new window if it says DepotDownloader is not recognised.) A QR code appears: scan it with the Steam phone app and approve. The QR code is Steam's own sign-in, shown by DepotDownloader (an open-source Steam download tool by SteamRE), not by this mod. The mod and its author never see your Steam name, password or sign-in; it is used for this one download and not saved. The file ends up somewhere under the `finals` folder. Right-click it, Properties, Digital Signatures: it must say **NVIDIA Corporation**. The version this build was tested with is 310.7.0.

## Step 2: install

`<SPT>` is your SPT folder, the one with `EscapeFromTarkov.exe`.

1. Copy the `BepInEx` folder from this zip into `<SPT>` and merge. You get `<SPT>\BepInEx\plugins\FrameWarpSpt\` with `FrameWarpSpt.dll`, `FwNative.dll` and `lateinput_helper.exe`.
2. Put `nvngx_latewarp.dll` in **both** of these folders (the setup script does this for you):
   - `<SPT>\EscapeFromTarkov_Data\Plugins\x86_64\` (next to the game's `nvngx_dlss.dll`)
   - `<SPT>\BepInEx\plugins\FrameWarpSpt\`
3. Start SPT.

Without the NVIDIA file the mod uses its own built-in warp (Advanced / Warp engine: Automatic). The built-in warp works, but NVIDIA's is the better tested one, so on an RTX card do Step 1. If you set Warp engine to Nvidia and the file is missing, Frame Warp stays off and a line on screen in raid says so.

To uninstall: delete `<SPT>\BepInEx\plugins\FrameWarpSpt`, the folder `<SPT>\BepInEx\FrameWarpSpt`, both copies of `nvngx_latewarp.dll` and `<SPT>\BepInEx\config\local.framewarp.spt.cfg`.

## Your first raid

The first time, the mod has to learn how your mouse turns the camera. Move the mouse normally. This can take up to a minute, once. It is saved, so later raids start warping within moments. It learns again, briefly, after you change mouse sensitivity, aiming sensitivity or invert.

Give it about 15 seconds after you spawn before you judge it. When it runs, the line at the top of the screen turns green and says `Frame Warp ON`.

## Keys

| Key | What it does |
|---|---|
| **F10** | Turns Frame Warp on and off at once. Use it to compare. |
| **F8** | Saves the next 32 pictures shown (about a tenth of a second) into `BepInEx\FrameWarpSpt\burst-<time>`. Causes a short stutter. Press it when something looks wrong and send that folder with your report. |
| **F7** | Side-by-side demo for recording a clip (see below). |
| **F9** | Direction check: saves four pictures into `BepInEx\FrameWarpSpt` (`dircheck_*.png`) to show whether the warp turns the right way. For bug reports only. |
| **F12** | The settings menu (BepInEx Configuration Manager). Tick "Advanced settings" to see everything. |

All keys except F12 can be changed in the menu. If another mod already uses one of them, change one of the two.

You can also edit `<SPT>\BepInEx\config\local.framewarp.spt.cfg` with the game closed.

## The readout

The line at the top of the screen in raid shows whether Frame Warp is on, how many pictures are shown against how many the game renders (Extra frames), and a rough estimate of the camera delay with and without the warp. If it says `idle:`, the words after it give the reason. "Cursor visible or no focus" is normal in menus and the inventory. Move it or hide it under Readout in the menu.

FPS counters (Steam, RTSS, GeForce overlay) show the pictures *shown*, extra ones included. The readout shows both numbers.

## Main settings

These are the settings you see in the F12 menu without ticking "Advanced settings". The defaults are meant to work as they are.

| Section / Setting | Default | What it does |
|---|---|---|
| Frame Warp / On | On | Turns Frame Warp on or off. |
| Frame Warp / On-off key | F10 | Key that turns it on or off in raid. |
| Frame Warp / Mode | Extra frames | Extra frames or Single warp (see "What it is"). |
| Extra frames / Target fps | 0 | Only in Extra frames. How many pictures are shown per second, the game's own included. 0 means your monitor's refresh rate. A number higher than your monitor can show makes pictures you never see and costs real fps. |
| Extra frames / Even spacing | On | Only in Extra frames. Keeps showing extra frames while you and your mouse stand still, so the shown frame rate stays steady. Off saves graphics card work, since those frames would look the same. Keep it on if your screen flickers in brightness when you stop moving (variable refresh on some OLED and VA screens). |
| Readout / Show | On | Shows the line at the top of the screen. |
| Readout / Details | On | Adds a second line: video memory in use on your graphics card (all programs together) out of its size, and the slowest frame of the last few seconds. "FULL" means the card is nearly out of video memory: expect stutter, and lower the texture quality. |
| Readout / Position | TopCentre | Where the line sits: TopCentre, TopRight or BottomCentre. |
| Laser / Keep laser steady | On | Holds your laser beam and dot still with the gun, so the beam does not trail behind on extra frames. |
| Laser / Laser follows gun | On | Places your laser beam after the camera's look-ahead turn, so it stays on the laser on your gun while you turn. May draw the beam twice with some laser mods. |
| Laser / Laser on top | On | Draws your own laser beam and dot on top of the finished picture, so they stay with the gun on every extra frame. Works only if Laser on top (test) is on as well. |
| Laser / Laser on top (test) | Off | The second switch that Laser on top needs. Tried in raids on the test PC; still off by default. |
| Laser / Laser follows screen effects | On | Works with Laser on top. The laser blurs when you are hit, fades in a flashbang's flash and when you die, and loses its colour when the picture turns grey. It does not follow blood on the screen or double vision. |
| Laser / Laser on top with night vision | On | Works with Laser on top and Laser follows screen effects. Keeps the laser on top while night vision goggles are on, drawn in the goggles' colour. Off: with goggles on the game draws the laser itself and it trails the gun while you turn. |
| Laser / Glow off | On | While Frame Warp is on, switches off the lit spot your own laser casts around its dot. That light is part of the scene, so on extra frames it would trail behind the dot. The beam and dot stay. |
| Laser / Strip size | 1.5 | Width of the held-still strip along the beam, in beam widths. |
| Side-by-side demo / Key | F7 | Turns the demo on or off in raid. |
| Side-by-side demo / Game fps | 30 | The frame rate the game is held to during the demo, 15 to 240. 30, 20 or 15 give the cleanest clip in a 60 fps recording. Higher values show the demo at high fps. |
| Side-by-side demo / Split position | 0.5 | Where the dividing line sits, from 0.2 to 0.8 of the screen width. |
| Side-by-side demo / Hide HUD | On | During the demo, hides the game's HUD and other mods' HUDs, so only the picture and the two captions are on screen. Everything comes back when the demo ends or when you open the inventory or a menu. Boxes that other mods draw the old way (PerfTracker's) stay; hide those with their own key. |
| Testing / Make bug report now | Off | Writes one file with everything a bug report needs (see "If something is wrong"). Switches itself off again. |
| Testing / Limit game fps | 0 | Holds the game's own frame rate to this many fps, to try low fps on a fast PC. 0 is off. Goes back to normal when you set 0, leave the raid or close the game. |

### Side-by-side demo

For recording a comparison clip. Press F7 in a raid. The screen splits: **left** is the game alone, **right** is the same moment with Frame Warp. The game is held to Game fps while it is on, and look-ahead is paused. Press F7 again, or end the raid, and both come back. It only starts in a raid with Frame Warp on and running and the menu closed. If it cannot start, a short note on screen says why.

## Advanced settings

Tick "Advanced settings" in the menu to see these. Most people never need them. They are listed by section name.

| Section | What is in it |
|---|---|
| Advanced | Wait for graphics card (costs fps) (off; costs about 20 fps when on). Fresh mouse reading (default on: this is the warp itself). NVIDIA file folder (where the mod looks for `nvngx_latewarp.dll`). Warp engine (Automatic: NVIDIA's Frame Warp when its file is there and the card takes it, otherwise the built-in warp; Nvidia; BuiltIn) and Built-in sharpening. |
| Advanced: Prediction | Look ahead (default LatchAndPredict; the other choices are Latch and Off): each frame is drawn from where the camera is about to be, so the warp has less to fix. Strength 0.85, Max sideways turn 6 degrees, Max up-down turn 4 degrees, Max time ahead 25 ms, Min turn speed 20 degrees per second, Off in magnified scopes (on), Grow at low fps (on), Max growth 3. |
| Advanced: Mouse | Remember mouse learning (on): keeps what the mod learned about your mouse in `BepInEx\FrameWarpSpt\lateinput-calibration.txt`. Free look (on): the warp also follows the mouse while you free look; at the very end of the head turn it shows no re-aim but keeps the extra frames going. Free look max error (0.7). Keep warping through state changes (on): the warp carries on when you start to sprint, jump or land. Cut fast flicks to the turn limit: always on now, the switch no longer does anything. A turn faster than the game allows while sprinting is shown up to the limit (switched off, the warp and the extra frames used to drop out during such turns). Forgive one odd frame (on): one frame where the game and the mouse disagree no longer switches the warp off. |
| Advanced: Movement | Warp movement (on, NVIDIA warp only unless Also on the built-in warp is switched on): also re-aims for walking and running, so strafing looks smoother, at the price of fringes beside the gun and around objects you pass. Fade near walls (off) turns it down close to walls and the ground, where the fringes are worst. Strength 0.5 (1 = smoothest strafing but more fringes around objects you pass, 0 = turning only). In the air (on). Up and down in the air (off). While vaulting (off, test feature). Max time ahead, Smoothing, Max speed. Fade at low fps (on) and its three limits. **Pause during screen effects** (on): see "Known limits". |
| Advanced: Low fps | Settings that keep the warp working when the game runs slowly (below about 60 fps): Age limit follows fps, Age limit in frames, Age limit max, Restart wait, Turn limit grows, Turn limit max, Full speed fps. |
| Advanced: Gun mask | Keeps your gun, arms and scope lens out of the warp so they stay fixed on screen. On (on), Legs too (on), See-through parts too (off), See through sight glass (on: in red-dot and holo sights the room seen through the glass moves with the rest of the room and only the dot stays on the gun), Goggles edge (on), Goggles edge max, Self check (on: switches the mask off for the raid if it ever covers far too much of the screen), Self check max, Refresh every, Show mask and Flip mask (tests). |
| Advanced: Laser | Blur size and Blur strength: how the laser looks when you are hit. |
| Advanced: Safety | Camera at eyes check (on), Camera state check (on), Off in magnified scopes (off), **Night vision and thermal** (Pause warp by default; the other choice is Warp (experimental)), **Pause during flash burn** (on; only used when the flash burn is not drawn again after the warp). Pause warp for these effects (empty): names of screen effects from other mods, separated by commas; while one is on, Frame Warp steps aside. The names come from the log line 'screen effect not known to Frame Warp'. |
| Advanced: HUD | Exact HUD (off) and HUD method (1). Leave them alone. |
| Advanced: Picture input | How the picture and depth are taken from the game: Show warped picture, Depth source, DLSS depth, Flip picture, Flip depth, the depth area settings, Depth at screen size, Pass-through test, Log sizes. Leave alone unless asked. Clean edge fill (off, untested in a raid): fills the strips the warp uncovers at the screen edges and beside the gun with a soft continuation of the picture; costs graphics card time on every picture. |
| Advanced: Screen effects | Effects that are fixed to the screen are drawn again after the warp, so they stay still while the world turns: Redraw veins after warp (on), Redraw dark edges after warp (on), Redraw flash burn after warp (on), Redraw goggle rim after warp (on: the dark rim stays still and the warp keeps running with night vision on; the grain still slides with the picture). Steady flashlight (experimental) (off; both modes): keeps a weapon light's bright spot from sliding, with Steady flashlight strength (0 = measured from the picture, for each light) and Steady flashlight limit (16). Tried in raids on the test PC: the spot stays in place; a slight flicker in the lit area can remain while you turn, more at low fps. |
| Advanced: Testing | Fixed turn right and Fixed tilt up (test angles), Flip camera view (leave on), Auto test every, Direction check now and Direction check key (F9), Save pictures key (F8), Save pictures by itself, Low fps log and Low fps log below, Log pauses (on: writes each pause and restart of the warp to the log, for bug reports). |
| Advanced: Find fps cost | For finding what the extra frames cost: Extra frame work, Thread safety only (fps test). These always go back to normal at every game start. |
| Advanced: Performance | New in 0.7.0, see below. Experiments: not listed in the F12 menu, set them in the config file (`BepInEx\config\local.framewarp.spt.cfg`). The same goes for the other 0.7.0 experiments below: Quick stop, Movement without guessing, Also on the built-in warp, Longer movement reach at low fps, Most slide per picture, Try extra frames again every, Gun outline margin, Cost log, Thread safety only and Pause extra frames the screen refuses. |

### New settings in 0.7.0

The main 0.7.0 changes (Extra frames as the default, free look, the readout's second line) have been played in raids on two PCs. The switches below are off by default unless the table says otherwise; the experiments among them have had little or no use in a raid. The ones marked *needs a new FwNative.dll* do nothing with an older `FwNative.dll` (the log says so).

| Section / Setting | Default | What it does |
|---|---|---|
| Advanced: Movement / Quick stop | Off | When you slow down, stop or switch between A and D, the extra frames stop pushing the camera the old way at once, instead of easing out. That easing is what makes the picture buzz back and forth on short A/D taps. Speeding up is smoothed as before. The movement warp can come out a little weaker while running on uneven ground. |
| Advanced: Movement / Movement without guessing | Off | Experimental. Instead of guessing where you will be, the extra frames glide to where the game already knows you will be on its next frame, and never past it. Walking and strafing should stop doubling, and the picture should not overshoot when you stop. It adds no quickness to movement, only smoothness. Turning is not affected. While it is on, Strength, Max time ahead, Quick stop, Longer movement reach at low fps and Movement follows input delay do not apply to movement (Fade at low fps and Pause during screen effects still do). The status line written to the log every 5 seconds shows which mode is in use. *Needs a new FwNative.dll*; with an older one the guessing movement is used, as before. |
| Advanced: Low fps / Longer movement reach at low fps | Off | At low fps the extra frames stop moving with you (after Max time ahead, 50 ms) while they still turn with the mouse. When on, that time grows like the mouse reading's age limit: 3 game frames below 60 fps, up to 150 ms. Only while "Age limit follows fps" is on. |
| Advanced: Prediction / Self-tuning look-ahead | Off | The mod always checks each look-ahead guess afterwards against where the mouse really went (written to the log). When on, it slowly lowers the guess, sideways and up-down on their own, when it keeps going too far: down to 0.3 x Strength, never above Strength. |
| Advanced: Gun mask / Gun outline margin (pixels) | 0 | Grows the held-still area around gun, arms and scope lens by 1 to 4 pixels, so the thin gun-coloured line at their edge stops sliding with the world. A little scene next to the gun is held still too. Each pixel draws the gun 4 more times into the mask (some processor and graphics card time). |
| Advanced: Performance (4 switches) | Off | Do not hold up the game while idle, Skip unused HUD work, Skip copies when no extra frame follows, Read pictures in place. Experimental savings in the extra frames, not yet measured. Off = same as before. *Needs a new FwNative.dll.* |
| Advanced: Testing / Cost log | Off | Writes a line every 10 seconds to `fwnative.log` with how long each step of Frame Warp takes. *Needs a new FwNative.dll.* |
| Advanced: Testing / Measure latency | Off | The readout then shows the measured time from your mouse to the picture, with Frame Warp and without ("camera latency X ms measured (Y without)"). Extra frames only. *Needs a new FwNative.dll.* |
| Extra frames / Try extra frames again every (s) | 2 | If no extra frame fits between two game frames, the mod tries one again this often, so a wrong time estimate cannot keep extra frames off for the rest of the raid. 0 = never. *Needs a new FwNative.dll.* |
| Advanced: Testing / Show unfilled areas | Off | Paints black every spot the warp could not fill, so you can see how much is being made up. For looking, not for play. *Needs a new FwNative.dll.* |

Also fixed in 0.7.0 (with Redraw goggle rim after warp on, the default): the night vision and thermal pause now only steps aside when the goggle rim really is drawn after the warp, so it keeps your Pause warp choice otherwise; and Goggles edge no longer holds the area inside the eyepieces still while the rim is drawn after the warp.

## What fps to expect

**Single warp** shows exactly the game's own fps. Its cost is small.

**Extra frames** costs real game fps: on the test PC about 10 to 15 fps out of roughly 100 in a raid (measured by eye on the readout, cause not fully found). In return it showed, at 4K on the test PC:

- 40 to 210 extra pictures per second while the game ran at 30 to 90 fps
- almost none above about 100 game fps, where the gap between two game frames is too short for one

Measured in raids on the test PC (NVIDIA warp, setting Measure latency): the time from mouse to picture was 2 to 7 ms with Extra frames, against 18 to 37 ms for the same frames without it. Other PCs will differ.

Set Target fps to what your monitor can show, or leave it at 0. If the game gets too slow, go back to Single warp.

Frame Warp helps most when the processor holds the frame rate back (normal for Tarkov), between about 40 and 90 fps. When the graphics card is already maxed out (the readout says so), for example at 4K without an upscaler or with heavy shader mods, Extra frames has no room to work and can feel worse: turn on DLSS or FSR upscaling to free the card up, or use Single warp, or turn it off with F10. At very low fps or after a long hitch it skips frames whose mouse reading is too old, and the readout says `idle: frame too old, low fps or a hitch`.

## Known limits

- **Weapon flashlights:** the bright spot can slide and jump back while you turn. Steady flashlight (experimental) under Advanced: Screen effects fixes the sliding; it is off by default. With it on, a slight flicker in the lit area can remain while you turn, more at low fps, and thin or cloth objects in the light can look wavy.
- **Night vision and thermal:** with Redraw goggle rim after warp on (the default), the warp keeps running with night vision on and the dark rim is drawn afterwards so it stays still; the grain still moves with the picture. Where the rim cannot be drawn that way (some thermal goggles, rims changed by other mods), or with that setting off, the warp pauses while the goggles are on and you see the game's own picture. It starts again about a quarter second after you flip them up. "Warp (experimental)" keeps warping, with the goggle grain and dark edge dragged along. Not well tested.
- **Low health and flashbang effects:** the red veins, wobble, motion blur and double vision are part of the picture that gets warped. By default the movement warp fades out while they show, and turning stays smooth. After a flashbang the burned-in bright spots are drawn again after the warp, so they stay still. Only if that redraw is not possible does the warp pause while they are on screen, which can last a while after a strong flash.
- **Laser when you are hit:** the blurred laser was drawn as a bundle of sharp lines; fixed in this build (checked in a raid).
- **Laser on top** does not hide behind bushes, smoke or edges, and does not follow blood on the screen or double vision. With night vision goggles on it keeps running and the laser is drawn in the goggles' colour (Laser on top with night vision, on by default; the goggles' grain does not show on the laser; tried in few raids so far). It is skipped under thermal and magnified scopes.
- **Screen edges stretch** a little on big, fast turns, and a hard flick can show a smeared strip at the side of the screen for a moment: the warp has no picture for what just came into view. You may also see slight fringes around nearby objects while you strafe.
- **Holo and red-dot sights:** while you turn fast aiming through the sight, the room seen inside the sight window can smear or repeat for a moment.
- **Brief drop-outs** (a short moment with no warp) can happen on state changes, for example vaulting, going prone or the game turning you toward a door.
- **Free look** is warped (new in 0.7.0). The gun stays fixed to the screen while the head turns, and right at the end of the head turn the picture is not re-aimed.
- **Magnified scopes:** look-ahead is off in scopes. If scopes look wrong, you can turn the warp off while scoped (Advanced: Safety / Off in magnified scopes).
- In the hideout Frame Warp runs while you walk around in first person, and pauses in the overview and the menus.
- Sometimes the picture goes dark, or a faint second gun appears, after entering a raid. Press F10 off and on.
- Things other mods attach to your arms are not held still.

## Other mods

- **HUD mods** that draw through the game's normal interface layer work without anything special.
- **Mods that add their own full-screen effect** (a screen shader, a filter, a custom overlay) may be dragged along by the warp and shimmer when you turn. If you see that, press F10 to check, then report the mod's name and version, a picture of the effect, and your log.
- **ODT Engine Fixes:** ODT keeps drawing every laser. Only while Laser on top (test) or Laser follows gun is switched on does Frame Warp take over the drawing of *your own* laser; every other laser stays with ODT. Untested in game.
- **FrameSweep:** its sprint turn limit is followed. That limit is FrameSweep's own: at high fps it lets you turn less far per second while sprinting than the game does. If sprint turning feels held back, look at FrameSweep's Sprint turn limit setting, not at Frame Warp.
- **acidphantasm brightlasers:** works. With Laser follows gun on, the beam may be drawn twice; leave that off.
- **Fontaine FOV Fix:** free look is warped. The drop-outs after the head reaches the end of its turn are fixed in this build (checked in raids).
- **PerfTracker** may also use F7. Change the key under Side-by-side demo.
- **Fika (co-op):** works. The mod only changes your own picture and how your own mouse is read; it sends nothing over the network, and other players do not need it. Played in raids hosted by a headless client. Not tested: spectating another player after you die. Do not install it on the headless client itself; it has nothing to do there.
- **VR mods:** not tested, and probably not useful. A VR headset already re-aims every picture to your head on its own, which is the same idea. Leave Frame Warp off (F10) in VR.

## It may not be the mod

DLSS upscaling itself causes some effects that look like bugs: shimmer around the gun, and shadows that bend at doorways. Press **F10** to turn Frame Warp off and look again. If it is still there with F10 off, it comes from the game, not from this mod.

## If something is wrong

Please send **one file** with a short description (what you did, what you saw, and which Mode you used):

- **After a crash or a freeze:** just start the game again. The mod notices that the last session did not close normally and writes `<SPT>\BepInEx\FrameWarpSpt\FrameWarp-crash-report-<time>.txt` by itself, with that session's logs in it. Send that file.
- **For anything else** (a visual problem, Frame Warp not starting): F12, Testing, tick **Make bug report now**, and send `<SPT>\BepInEx\FrameWarpSpt\FrameWarp-report.txt`.
- If you can see the problem: also press **F8** in the raid while it is happening and send the newest `burst-<time>` folder from the same place.

The report holds the mod's logs, the game's log, your Frame Warp settings, your plugin list and your PC's processor, graphics card and driver. Sign-in tokens and your Windows user name are taken out. Nothing is sent anywhere by the mod: the file stays on your PC until you send it.

Common cases:

- **Picture goes dark or a faint second gun appears after entering a raid:** press F10 off and on.
- **A yellow line says nvngx_latewarp.dll is missing:** (it may say "step 3 in README.txt"; that means Step 1 and Step 2 in this file) close the game and do Step 1 again. Check the file is in **both** folders from Step 2.
- **You have an RTX card and the file, but Frame Warp never starts:** NVIDIA's part did not start. "Not found" lines in the log usually mean the file is missing from `EscapeFromTarkov_Data\Plugins\x86_64\`.
- **DLSS stops working or the game crashes at start after adding the NVIDIA file:** check the file is in `EscapeFromTarkov_Data\Plugins\x86_64\` and signed by NVIDIA. If it still happens, remove both copies.
- **It stays idle in the first raid:** it needs mouse movement to learn (up to a minute, once). If it never starts, the log says why.
- **Antivirus flags `lateinput_helper.exe`:** it reads raw mouse movement in its own process, so the warp knows the newest mouse position. It never sends input or moves the cursor. If you do not trust it, do not use the plugin.
- **Updating from an older version:** your settings file keeps the values it already has. Setting names changed in 0.6.3 and saved values were carried over. To get all the new defaults, delete `local.framewarp.spt.cfg` with the game closed. It is made again on the next start.

## Is it safe? Everything is open

All of this mod's own code is in this repository, so anyone can read exactly what it does or build it themselves (see `BUILDING.md`).

| File in the zip | What it is | Its source |
|---|---|---|
| `FrameWarpSpt.dll` | The plugin: settings, the hooks into the game's camera, the readout. | `plugin\`, `hook\`, `mask\`, `lateinput\LateInput.cs` |
| `FwNative.dll` | The graphics part: runs the warp and shows the extra frames. | `native\`, `lateinput\lateinput.cpp` |
| `lateinput_helper.exe` | A small program the mod starts with the game and that closes with it. It reads **mouse movement only**, so the warp knows where you are aiming. | `lateinput\lateinput_helper.cpp` (about 40 lines) |
| `setup\get-framewarp-runtime.ps1` and `.cmd` | The setup script. Plain text: open it in Notepad and read it before you run it. | It is its own source |

What the mod does and does not do:

- **No internet.** The plugin, the graphics part and the helper contain no network code at all. Nothing is uploaded, and there is no update check or telemetry.
- **No keyboard reading by the helper.** It asks Windows for mouse movement only. The plugin reads its own hotkeys (F10 and the others in the Keys section) the normal way every mod does.
- **Bug reports stay on your PC.** "Make bug report now" writes a text file into `BepInEx\FrameWarpSpt\`. It lists your Windows version, processor, memory, graphics card and driver, the mod's settings and its recent log lines. You decide whether to send it to anyone.
- **Files it writes:** its settings in `BepInEx\config\`, and its logs and reports in `BepInEx\FrameWarpSpt\`. Nothing outside your SPT folder.

What the setup script does, in order:

1. Looks for your SPT folder (it scans your drives for `EscapeFromTarkov.exe` next to BepInEx) and refuses a live Tarkov install.
2. Reads where Steam is installed from the Windows registry, to see if THE FINALS is already on your PC. It only reads; it changes nothing in the registry.
3. If the game is not installed, it asks before installing DepotDownloader through `winget` (Microsoft's own installer), then runs it to download that one NVIDIA file. This is the only step that uses the internet, and it is DepotDownloader and Steam doing it, not this mod.
4. Checks that the file is really signed by NVIDIA and refuses it if not.
5. Copies the file into the two folders named in Step 2, backing up any file already there.

The `.cmd` file only starts the `.ps1` file. It uses `-ExecutionPolicy Bypass` because Windows blocks downloaded scripts by default; that switch applies to this one run and changes no setting on your PC. Run it with `-WhatIf` to see what it would do without it doing anything.

Why an antivirus might still complain: a small unsigned program that reads the mouse, and a DLL that hooks a game's drawing, look unusual to automated scanners even when harmless. Upload the zip to virustotal.com yourself if you want a second opinion, or build from source.

## Licence, risk and credits

- **Use at your own risk.** This is unofficial and unsupported. Nothing here is a promise that it is legal where you live or allowed by any game's terms.
- NVIDIA has not licensed `nvngx_latewarp.dll` for use outside THE FINALS, and there is no right to redistribute it. That is why it is not in this zip.
- Offline SPT only. Never use it on live Escape from Tarkov.
- Not affiliated with or endorsed by NVIDIA, Embark Studios, Battlestate Games or the SPT project.
- `FwNative.dll` includes NVIDIA's NGX SDK library under NVIDIA's licence. See `THIRD-PARTY-NOTICES.md` and the `licenses` folder, both inside `BepInEx\plugins\FrameWarpSpt\` in the zip.
- Our own code is open source under the MIT licence and provided as-is. See `LICENSE` (`LICENSE.txt` in the zip).
- **Look-ahead idea: chasm** (GitHub: chasmlol), from the MIT-licensed `reflex2-framewarp-reshade`. The groundwork for driving the runtime and the file download method come from chasm's Warp Lab (MIT).
- **NVIDIA** for Frame Warp and the NGX SDK.
