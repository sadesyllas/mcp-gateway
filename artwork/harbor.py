"""Build the portal's static illustrations and single, script-free Rive project.

Edit the vector layers below, then run this file with Python 3 and Rive CLI
1.12.0. The official SVG importer handles curves, strokes and layer order.
Only named groups move. No account or publish step is involved here.
"""
from pathlib import Path
import subprocess
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
ASSETS = ROOT / "src/Hosts/MCPGateway.Portal.Host/Assets"
BUILD = ROOT / "artwork/build"
PROJECT = BUILD / "harbor"

# Each scene selects its own sky, horizon, landmarks and journey.
# Movement is (horizontal travel, vertical travel) over one four-second shot.
SCENES = {
    "harbor": ("b6eee4", "448ba0", "245470", "lighthouse", (90, 117, .57), (30, 2)),
    "inlet": ("ffe0a6", "e89274", "834557", "village", (105, 127, .46), (78, -2)),
    "channel": ("a4ddff", "5385be", "284a79", "bridge", (40, 108, .71), (120, 9)),
    "voyage": ("b1ead4", "2e9e9a", "145762", "village", (159, 46, 1.28), (40, 4)),
    "crossing": ("d8d2ff", "8674c3", "433679", "bridge", (203, 115, .65), (-140, 0)),
    "arrival": ("ffe1a0", "ed9168", "993e4a", "lighthouse", (101, 100, .81), (84, 6)),
    "sunset": ("ffb59c", "be6985", "623b70", "village", (178, 113, .61), (-95, -14)),
    "mist": ("c9d6ec", "7285b4", "354169", "lighthouse", (104, 115, .72), (-34, 3)),
    "dusk": ("b8b2ec", "7371b7", "363d76", "bridge", (114, 110, .74), (140, -23)),
}

LIGHTHOUSE = """
<path fill="#112d46" d="M296 172l24-21 25-2 14-14 40-7 22-21 39-2v86z"/>
<path fill="#30617b" d="M303 169l15-14 24 2-17 5 18 2-6 10zM397 144l21-32 19 1-20 8z"/>
<path fill="#fffae5" d="M357 144l9-80h22l9 80z"/>
<path fill="#ff654b" d="M360 115l3-24h28l3 24zM365 77l1-15h22l2 15z"/>
<path fill="#17283c" opacity=".22" d="M383 64h5l9 80h-9z"/>
<path fill="#132f46" d="M356 59h42v6h-42zM361 42l16-15 17 15zM364 40h26v21h-26zM371 143v-9a5 5 0 0 1 10 0v9zM373 80h4v8h-4zM373 98h4v8h-4z"/>
<path fill="#ffe584" d="M367 43h8v13h-8zM378 43h8v13h-8z"/>
<path fill="none" stroke="#132f46" stroke-width="2" d="M377 29V17M356 60v-8h42v8"/>
<path fill="#ff6245" d="M377 15l20 5-20 4z"/>
<path fill="#0c2438" d="M309 180q63-62 151-35v46z"/>
<path fill="#f3b04d" d="M326 157q33-25 64-15l-29 3-8 7z"/>
"""
VILLAGE = """
<path fill="#184359" d="M239 170q102-31 221-138v158z"/>
<path fill="#33636e" d="M262 167q60-22 165-102l-60 61z"/>
<path fill="#fff3ce" d="M307 149v-31l21-18 25 18v31zM376 115V83l18-14 18 14v32zM351 142V90h12v52z"/>
<path fill="#ff6047" d="M298 121l29-27 31 27h-12l-18-15-19 15zM368 85l26-22 24 22h-13l-11-11-14 11zM345 95l12-27 13 27z"/>
<path fill="#18374a" d="M323 149v-19h9v19zM354 100h5v10h-5zM381 91h6v9h-6zM393 91h6v9h-6z"/>
<path fill="#0e3044" d="M246 175q107-57 214-80v100z"/>
<path fill="#39767b" d="M346 148l60-30 20-2-45 21zM405 157l55-26v17z"/>
"""
BRIDGE = """
<path fill="none" stroke="#223b60" stroke-width="3" d="M0 94q66-1 100-53 118 159 255 3 48 69 105 53M52 82v29m21-47v47m58-36v36m21-18v18m151-18v18m20-32v32m60-35v35m25-21v21"/>
<path fill="#233656" d="M94 39h12v133H94zM349 41h12v132h-12zM0 109h460v8H0zM76 171v-14h48v14zM330 171v-14h50v14z"/>
<path fill="#fb704c" d="M94 39h7v115h-7zM349 41h7v113h-7zM0 106h460v4H0z"/>
<path fill="#122d46" d="M0 141l47 11 34 21-81 17zM460 102l-50 38-105 43 155 18z"/>
"""
BOAT = """
<path fill="#152e48" d="M4 104h130l-17 17H28zM65 3h4v102h-4z"/>
<path fill="#fff9df" d="M62 13Q44 67 11 97h51zM72 23q8 48 4 74h49z"/>
<path fill="#ff6245" d="M62 13Q53 37 44 52h18zM72 23l24 33H77zM69 4l29 6-29 7zM9 108h120l-5 5H15z"/>
<path fill="#ffca64" d="M62 58H40L26 79h36z"/>
<path fill="#0d2943" d="M83 108h5v5h-5zM95 108h5v5h-5zM71 108h5v5h-5z"/>
<path fill="#fcf5dd" d="M10 120q44-4 96 1l36-5-11 8H16z"/>
"""


def scene(name, sky, sea, island, landmark, boat, travel):
    x, y, scale = boat
    sun_x = 282 if landmark == "bridge" else 202 if landmark == "village" else 261
    sun_y = 136 if name in {"sunset", "dusk"} else 79
    landscape = {"bridge": BRIDGE, "village": VILLAGE, "lighthouse": LIGHTHOUSE}[landmark]
    return f"""<svg xmlns="http://www.w3.org/2000/svg" width="460" height="228" viewBox="0 0 460 228">
<path fill="#{sky}" d="M0 0h460v228H0z"/>
<g id="sun"><circle fill="#fff5c3" cx="{sun_x}" cy="{sun_y}" r="51"/></g>
<g id="wind">
<path fill="#fffcf0" d="M52 57q1-10 15-10 11-27 38-11 15-5 20 9 23-3 27 12zM135 82q5-13 18-11 13-21 31 1 19 0 22 10zM273 33q14-15 30-7 21-16 36 7z"/>
<path fill="#1e3c56" d="M226 55q11-3 15 3 1-8 11-10-9 5-10 16-6-8-16-9zM262 71q9-2 13 2 4-6 14-6-9 2-14 11-4-6-13-7zM195 42q6-3 11 1 1-5 9-6-6 4-7 12z"/>
</g>
<path fill="#{sea}" d="M0 101l72 23 48-5 18 7 47-7 80 37 75-23 120-47v142H0z"/>
<path fill="#{island}" d="M0 126l55 3 33 14 38-4 97 28H0zM460 84l-27 11-55 6-28 31-105 34h215z"/>
{landscape}
<g id="tide">
<path fill="#fff7d7" d="M-20 173h98l34 2H-20zM182 168h129l-29 3h-99zM188 184h107l-39 3h-68zM154 199h86l-32 3h-54zM290 193h103l-12 3h-91zM35 209h93l-11 3H35zM225 214h54l-14 3h-40z"/>
</g>
<g id="boat"><g transform="translate({x} {y}) scale({scale})">{BOAT}</g></g>
<path fill="#{island}" d="M0 206q60 0 99 22H0zM460 190q-58 2-102 18l-46 6-40 14h188z"/>
<path fill="#122f47" d="M0 171l21 8 15 31 47 18H0zM460 174l-9-33-10 33h5l-13 18h6l-12 11-8-67-11 45h4l-15 19h8l-24 15-44 13h123z"/>
</svg>"""


def animate(board, index, motion):
    # The importer gives these named groups no transforms. Apply additive
    # translations to their children via the group, leaving paths untouched.
    board.set("id", f"0:{index}")
    board.set("x", str(index * 5))
    board.set("defaultStateMachineId", f"0:{index+1}")
    machine = ET.SubElement(board, "StateMachine", name="Sail", id=f"0:{index+1}")
    layer = ET.SubElement(machine, "StateMachineLayer", name="Coast")
    ET.SubElement(ET.SubElement(layer, "EntryState"), "StateTransition", stateToId=f"0:{index+2}")
    ET.SubElement(layer, "AnimationState", id=f"0:{index+2}", animationId=f"0:{index+3}")
    timeline = ET.SubElement(board, "LinearAnimation", name="Passage", duration="240", id=f"0:{index+3}")
    layers = {"boat": motion, "wind": (30, -3), "sun": (0, 25 if motion[0] < 0 else -18), "tide": (-20, 1)}
    for offset, (name, (dx, dy)) in enumerate(layers.items(), start=4):
        target = board.find(f"Node[@name='{name}']")
        target.set("id", f"0:{index+offset}")
        obj = ET.SubElement(timeline, "KeyedObject", objectId=target.get("id"))
        for axis, delta in (("x", dx), ("y", dy)):
            prop = ET.SubElement(obj, "KeyedProperty", property=axis)
            for i, t in enumerate((0, .17, .5, .83, 1)):
                bob = (0, -4, 2, -3, 0)[i] if axis == "y" and name == "boat" else 0
                ET.SubElement(prop, "KeyFrameDouble", value=str(delta * t + bob),
                              frame=str(i * 60), interpolationType="linear")


def build():
    PROJECT.mkdir(parents=True, exist_ok=True)
    (PROJECT / "rive.yaml").write_text("name: harbor\n")
    root = ET.Element("Rive", version="1", kind="fragment")
    for number, (name, options) in enumerate(SCENES.items(), start=1):
        svg = ASSETS / (name + ".svg")
        svg.write_text(scene(name, *options) + "\n")
        imported = BUILD / (name + ".rml")
        subprocess.run(["rive", "svg", svg, "--force", "--quiet", f"--out={imported}"], check=True)
        board = ET.parse(imported).find("Artboard")
        animate(board, number * 100, options[-1])
        root.append(board)
    ET.indent(root)
    ET.ElementTree(root).write(PROJECT / "scene.rml")
    subprocess.run(["rive", PROJECT, "--verify"], check=True)
    for name in SCENES:
        for tick in (0, 150):
            subprocess.run(["rive", PROJECT, f"--artboard={name}", f"--advance={tick}",
                            f"--screenshot={BUILD}/{name}-{tick}.png"], check=True)
        assert (BUILD / f"{name}-0.png").read_bytes() != (BUILD / f"{name}-150.png").read_bytes()


if __name__ == "__main__":
    build()
