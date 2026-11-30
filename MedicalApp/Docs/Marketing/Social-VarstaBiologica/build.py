import re, subprocess, pathlib
from PIL import Image
root = pathlib.Path(__file__).parent
svg = (root / "assets" / "qr-bio.svg").read_text()
svg = re.sub(r'width="\d+mm" height="\d+mm"', "", svg, count=1).replace("<path", '<path fill="#3A4A40"')
T = {
    "RO": dict(lang="ro", badge="NOU!! Vârsta biologică!", h1="Cât de <em>tânăr</em> este, de fapt, organismul tău?",
               sub="Din 9 analize uzuale de sânge și vârsta ta, calculăm vârsta biologică prin metoda științifică PhenoAge (Levine, 2018).",
               tag="Exemplu de rezultat", chrono="Vârsta din buletin", bio="Vârsta biologică", bioval="49,7", delta="−18,3 ani",
               note="Exemplu ilustrativ, cu valori fictive.", cta="Încarcă buletinul de analize<br>și află-ți vârsta biologică",
               disc="Estimare statistică, nu diagnostic medical."),
    "EN": dict(lang="en", badge="NEW!! Biological age!", h1="How <em>young</em> is your body, really?",
               sub="From 9 routine blood tests and your age, we calculate your biological age with the scientific PhenoAge method (Levine, 2018).",
               tag="Sample result", chrono="Age on the report", bio="Biological age", bioval="49.7", delta="−18.3 years",
               note="Illustrative example with fictitious values.", cta="Upload your lab report<br>and discover your biological age",
               disc="Statistical estimate, not a medical diagnosis."),
}
SIZES = {"1080": (1080, ""), "Story_1080x1920": (1920, "v")}
tpl = (root / "template.html").read_text()
for lang, t in T.items():
    for suffix, (h, cls) in SIZES.items():
        html = tpl.replace("{{qr-bio}}", svg).replace("{{h}}", str(h)).replace("{{cls}}", cls)
        for k, v in t.items(): html = html.replace("{{" + k + "}}", v)
        tmp = root / "post.html"; tmp.write_text(html)
        name = f"MyMedicalApp_VarstaBiologica_{suffix}" + ("" if lang == "RO" else "_EN")
        png = root / f"{name}.png"
        subprocess.run(["google-chrome", "--headless=new", "--no-sandbox", "--disable-gpu", "--hide-scrollbars", f"--window-size=1080,{h}",
                        "--virtual-time-budget=15000", f"--screenshot={png}", f"file://{tmp}"], check=True,
                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        Image.open(png).convert("RGB").save(root / f"{name}.jpg", quality=92)
        tmp.unlink(); print(name, Image.open(png).size)
