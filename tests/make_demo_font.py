"""从轮廓生成独立的界面测试字面。每 em 1000 单位，字高 700。"""
from pathlib import Path

from fontTools.fontBuilder import FontBuilder
from fontTools.pens.ttGlyphPen import TTGlyphPen


def shape(*paths):
    pen = TTGlyphPen(None)
    for path in paths:
        pen.moveTo(path[0])
        for point in path[1:]:
            pen.lineTo(point)
        pen.closePath()
    return pen.glyph()


# 外轮廓顺时针，字腔逆时针。
glyphs = {
    ".notdef": shape([(60, 0), (60, 700), (580, 700), (580, 0)],
                     [(120, 60), (520, 60), (520, 640), (120, 640)]),
    "space": shape(),
    "T": shape([(30, 580), (30, 700), (610, 700), (610, 580),
                (386, 580), (386, 0), (254, 0), (254, 580)]),
    "Y": shape([(18, 700), (166, 700), (320, 414), (474, 700),
                (622, 700), (386, 283), (386, 0), (254, 0), (254, 283)]),
    "P": shape([(64, 0), (64, 700), (478, 700), (586, 592),
                (586, 358), (478, 250), (192, 250), (192, 0)],
               [(192, 370), (425, 370), (458, 403), (458, 547),
                (425, 580), (192, 580)]),
    "E": shape([(64, 0), (64, 700), (580, 700), (580, 580), (192, 580),
                (192, 410), (526, 410), (526, 290), (192, 290), (192, 120),
                (580, 120), (580, 0)]),
    "S": shape([(52, 100), (52, 201), (180, 201), (180, 150), (210, 120),
                (430, 120), (460, 150), (460, 242), (430, 272), (150, 312),
                (52, 410), (52, 600), (152, 700), (488, 700), (588, 600),
                (588, 499), (460, 499), (460, 550), (430, 580), (210, 580),
                (180, 550), (180, 458), (210, 428), (490, 388), (588, 290),
                (588, 100), (488, 0), (152, 0)]),
}

font = FontBuilder(1000, isTTF=True)
font.setupGlyphOrder(list(glyphs))
font.setupCharacterMap({32: "space", **{ord(g): g for g in glyphs if len(g) == 1}})
font.setupGlyf(glyphs)
font.setupHorizontalMetrics({
    name: ({"space": 300}.get(name, 640), getattr(glyph, "xMin", 0))
    for name, glyph in glyphs.items()
})
font.setupHorizontalHeader(ascent=800, descent=-200)
font.setupNameTable({
    "familyName": "Meridian Demo",
    "styleName": "Regular",
    "uniqueFontIdentifier": "TypeMeridian Demo Regular 1.000",
    "fullName": "Meridian Demo Regular",
    "psName": "MeridianDemo-Regular",
    "version": "Version 1.000",
})
for name_id, text in [(1, "墨衡测试体"), (2, "常规"), (4, "墨衡测试体 常规")]:
    font.font["name"].setName(text, name_id, 3, 1, 0x804)
font.setupOS2(sTypoAscender=800, sTypoDescender=-200, usWinAscent=800,
              usWinDescent=200, usWeightClass=400, sCapHeight=700, achVendID="TMRD")
font.setupPost()
font.setupMaxp()
output = Path(__file__).resolve().parents[1] / "artifacts" / "recycle-fixtures"
output.mkdir(parents=True, exist_ok=True)
font.save(output / "Demo.ttf")
