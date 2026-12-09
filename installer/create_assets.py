from pathlib import Path
from PIL import Image, ImageDraw
import sys
assets = Path(sys.argv[1])
assets.mkdir(parents=True, exist_ok=True)
im = Image.new('RGBA', (256, 256), (0, 0, 0, 0))
d = ImageDraw.Draw(im)
d.rounded_rectangle((8, 8, 248, 248), radius=58, fill=(19, 20, 25, 255), outline=(79, 112, 145, 255), width=7)
d.ellipse((36, 36, 220, 220), fill=(42, 59, 77, 255), outline=(128, 183, 231, 255), width=6)
d.ellipse((83, 91, 105, 121), fill=(230, 240, 250, 255))
d.ellipse((151, 91, 173, 121), fill=(230, 240, 250, 255))
d.arc((78, 91, 178, 181), start=18, end=162, fill=(230, 240, 250, 255), width=11)
im.save(assets / 'cs2a.ico', format='ICO', sizes=[(256,256),(128,128),(64,64),(48,48),(32,32),(16,16)])
for name in ('weapon_ak47.png', 'weapon_m4a1s.png', 'weapon_awp.png'):
    path = assets / name
    if not path.exists() or path.stat().st_size < 5000:
        canvas = Image.new('RGBA', (640, 280), (0, 0, 0, 0))
        dr = ImageDraw.Draw(canvas)
        dr.rounded_rectangle((20, 20, 620, 260), radius=26, fill=(27, 30, 37, 235), outline=(72, 100, 130, 180), width=3)
        dr.text((44, 112), name.replace('weapon_', '').replace('.png', '').upper(), fill=(180, 205, 230, 255))
        canvas.save(path)
