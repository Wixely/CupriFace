using CupriFace;
using CupriFace.Demo;
using CupriFace.Interaction;
using CupriFace.Media;
using CupriFace.Media.Decoding;
using CupriFace.Samples.Viewer;
using CupriFace.Shell;

// Desktop host showing the full Showcase (controls, overlays, layout, motion — tabbed).
// The identical ShowcaseApp runs in the browser via the web hosts (samples/WebWasm, samples/WebLlvm).
//
// Video attaches HERE, at the composition root — never in the shared app class, which the wasm
// host also compiles (it must not drag desktop codecs into the browser build). The WebM backend
// wires only when the cupricodecs native library is present (packaged apps carry it in
// runtimes/<rid>/; running from source, drop a codecs.yml artifact into native/<rid>/).
// Without it the video card shows its poster with disabled controls.
// `--app mobile` runs the phone-first sample in a phone-shaped window — the fast dev loop for
// mobile UI work (edit, F5, no emulator), and the proof the SAME app runs on desktop unchanged.
// --gamepad turns the arrows into a D-pad and lets two of them make a corner. A FLAG rather than
// the default because it changes what the arrow keys do: in an ordinary application they move a
// caret and scroll a view, and the Showcase is an ordinary application. A game would set these in
// Configure and never think about it again.
//
// A controller works WITHOUT the flag — its D-pad arrives as arrow keys and its stick navigates by
// geometry regardless — but the arrows then step through the markup rather than the screen, which
// is the thing worth looking at. See CupriDocument.ArrowKeyNavigation.
var gamepad = args.Contains("--gamepad");
void Controller(CupriDocument doc)
{
    if (!gamepad) return;
    doc.ArrowKeyNavigation = NavigationMode.Spatial;
    doc.DiagonalNavigation = true;
    Console.WriteLine("[Viewer] gamepad navigation ON: arrows move by geometry, two together make a corner.");
    Console.WriteLine("[Viewer] set CUPRIFACE_KEY_DEBUG=keys.log to see what the pad actually sends.");
}

if (args.SkipWhile(a => a != "--app").Skip(1).FirstOrDefault() == "mobile")
{
    DesktopHost.Run(new MobileApp(), Controller);
    return;
}

var section = args.SkipWhile(a => a != "--section").Skip(1).FirstOrDefault(); // e.g. --section images
// --sleep turns on CupriApp.SleepWhenIdle: with nothing animating the window waits for the OS
// instead of looking 125 times a second; CUPRIFACE_LOOP_DEBUG=1 prints what the loop is doing.
// VIEWER_SLEEP=1 is the same switch for a harness that launches the Viewer without arguments
// (tests/UiaSmoke), so the UIA gate can be run against a window that sleeps.
var sleep = args.Contains("--sleep") || Environment.GetEnvironmentVariable("VIEWER_SLEEP") is "1";
if (sleep) Console.WriteLine("[Viewer] SleepWhenIdle ON: the frame loop stops while nothing is happening.");
// --coalesce turns on CupriApp.CoalescePointerMoves: of the pointer moves that arrive between two
// frames, only the last reaches the document.
var coalesce = args.Contains("--coalesce");
if (coalesce) Console.WriteLine("[Viewer] CoalescePointerMoves ON: one pointer move per frame reaches the document.");
DesktopHost.Run(new ShowcaseApp(section) { SleepsWhenIdle = sleep, CoalescesPointerMoves = coalesce }, doc =>
{
    if (NativeDecoders.Available)
        doc.UseVideo(new WebmVideoBackend(new NativeDecoders(), SdlAudioSink.TryCreate()));

    // The 3D viewport attaches here for the same reason video does — ShowcaseApp is shared with the
    // browser and Android hosts and must not reference a desktop GL stack. Returns null (and the
    // page shows its poster) on a machine with no usable OpenGL; the Showcase is not a 3D app.
    Teapot3dSurface.TryAttach(doc, Console.WriteLine);
    Controller(doc);
});
