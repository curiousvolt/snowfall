# Snowfall

A little Windows desktop toy, inspired by the "Let it snow" holiday surprise in the Claude app,
where snow piles up on the message box and you can grab it. Here, snow falls over your screen and piles up on top of every open
window, like snow on a box, and on the ledge above the taskbar. Snow rises right where it lands,
and the wind leaves some spots more sheltered than others, so each window grows its own soft,
grainy mounds. Where a slope gets too steep, snow slides down it, and at a window's ends it
curves over the edge and falls off. The surface you see is a softly smoothed version of the pile
that eases into place, so the outline stays one flowing line and never jumps. Move a window and its snow rides
along (shake it hard and some falls off). Close or minimize it and the snow tumbles away.

## How the snow behaves

The goal is snow that acts like real snow, the way it does in the Claude app's version: you don't
pick a "mode" or a tool, you just touch it.

- **It piles up and wraps the corners.** Snow builds into soft mounds on every window top and on the
  ledge above the taskbar. On Windows 11 the snow follows the window's rounded corners and drapes over them.
- **Your pointer pushes it.** Move the mouse through the snow, without clicking, and it gets shoved
  ahead of the pointer like snow in front of a hand. Push it sideways off the end of a window to clear it,
  or swipe down through a mound to scatter it both ways. Move fast and some of it puffs away as powder.
- **Press on it to grab a snowball.** Hold the button down and keep moving through the snow: the ball
  rolls along the pile, picks snow up and grows, so you can make a snowball any size you want.
- **Let go gently to drop it.** It lands on the window top or taskbar below and stays there.
- **Flick to throw.** Swing the mouse and let go: the snowball flies into the screen and splats on the
  window it hits. The splat slides down and fades after a few seconds. A snowball that hits a snowman knocks it to pieces.
- **Stack to build a snowman.** Drop a second ball onto a first: the snowman gets black eyes that follow
  your pointer, a carrot nose and stick arms. A third ball adds an orange scarf. Each ball shrinks to be
  smaller than the one under it, and a fourth ball makes the whole snowman collapse back into snow.
- **Pick its head back off.** Press on a snowman and you lift its top ball off, so you can move it or throw it.
- **Smash it.** Double-click a snowman or a snowball, or right-click it, and it bursts into snow.

| What | How |
|---|---|
| Push snow | Just move the pointer through it |
| Make a snowball | Press on snow and drag through the pile to grow it |
| Drop it | Hold still and let go |
| Throw it | Flick the mouse as you let go |
| Build a snowman | Drop balls on top of each other (two, then three) |
| Lift a snowman's head off | Press on the snowman |
| Smash a snowman or snowball | Double-click it, or right-click it |
| Make a snowball anywhere, not just on a pile | **Ctrl+Alt+S** (play mode). Esc or Ctrl+Alt+S again to go back |
| More or less snow, melt the snowmen, clear all the snow, exit | Right-click the snowflake icon near the clock |

Clicks anywhere except on snow, snowballs and snowmen go straight through to your apps, so you can keep
working while it snows. A press that starts on snow is kept for the snow and doesn't reach the window
under it. Maximized windows don't collect snow (their top is the edge of the screen), so snow falls past them to the taskbar.

`preview.png` shows the mounds after about 90 seconds. `play-preview.png` shows, from top to bottom: a
snowy window, the pointer pushing the snow to the right, the window after that, and a ball rolled
along the snow growing to a big snowball.

## Build the .exe yourself

1. Install the **.NET 8 SDK** for Windows: https://dotnet.microsoft.com/download/dotnet/8.0
2. Open a terminal (PowerShell or Command Prompt) in the `src` folder.
3. Run:

   ```
   dotnet publish -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
   ```

4. Your app is at `src\bin\Release\net8.0-windows\win-x64\publish\Snowfall.exe`.
   It's one file (about 70 MB) that runs on any 64-bit Windows 10 or 11 PC with nothing else installed.

Other options:

- **Small exe (about 200 KB)** that needs the free .NET 8 Desktop Runtime installed on the PC:
  `dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true`
- **Arm laptops** (Surface Pro X and similar): use `-r win-arm64` instead of `-r win-x64`.
- **Just run it while editing:** `dotnet run` in the `src` folder.

## Sharing it

Zip `Snowfall.exe` and send it. Because the exe isn't code-signed, Windows SmartScreen may say
"Windows protected your PC" the first time. Click **More info**, then **Run anyway**.

To start it with Windows, press Win+R, type `shell:startup`, and put a shortcut to `Snowfall.exe` in that folder.

## How it works (for the curious)

- `OverlayForm.cs`: one borderless window stretched over every monitor. It is a *layered* window,
  so each pixel can be partly transparent, and it is always "transparent to the mouse", so clicks fall
  through to whatever is underneath. It handles pushing, carrying, throwing and smashing.
- `MouseHook.cs`: a low-level mouse hook. It only keeps a press for itself when the press lands on snow,
  a snowball or a snowman; every other click passes straight on to your apps.
- `LayeredCanvas.cs`: a screen-sized image with an alpha channel. Each frame (about 60 per second)
  is drawn with normal GDI+ calls and pushed to the screen with `UpdateLayeredWindow`.
- `WindowTracker.cs`: finds the open app windows, front to back, and follows them as they move.
- `SnowField.cs`: the falling flakes, the breeze, and the snow piles on window tops and above the taskbar.
  Snow only lands where a window's top edge isn't hidden behind another window.
- `Snowman.cs`: snowballs, snowmen, and their drawing (balls, eyes, nose, arms, scarf).
- `Puffs.cs`: the little bursts of powder.
- `Splats.cs`: snowballs that hit a window, sliding down and fading.

Ideas to try next: a hat, or snowmen that wave when the pointer comes close.
