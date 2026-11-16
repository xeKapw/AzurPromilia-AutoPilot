"""小型HUD离屏抗锯齿绘制；纯图片，不创建窗口或游戏输入。"""
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont

from skibo.hud_model import HUD_WIDTH, HUD_HEIGHT, BUTTON_RECT, MINIMAP_RECT, project_minimap

SCALE = 3
FONT_SIZES = dict(small=12, body=13, title=14, metric=17)


def _font(size, *, numeric=False):
    directory = Path('C:/Windows/Fonts')
    names = ('seguisb.ttf', 'msyhbd.ttc') if numeric else ('msyhbd.ttc', 'seguisb.ttf')
    for name in names:
        path = directory / name
        if path.is_file():
            return ImageFont.truetype(str(path), size * SCALE)
    return ImageFont.load_default(size=size * SCALE)


_FONTS = {}


def render_hud(state):
    """3倍采样后缩回物理像素；外圆角使用真实alpha，不裁成硬Region。"""
    from skibo.patrol_hud import _token_rgb, _blend_rgb, _HUD_ALPHA
    colors = {name: _token_rgb(name, state.theme, state.palette) for name in (
        'background', 'foreground', 'card', 'muted_foreground', 'primary', 'warning', 'destructive')}
    colors['border'] = (_token_rgb('border', state.theme, state.palette) if state.theme == 'light'
                        else _blend_rgb((255, 255, 255), colors['background'], .13))
    image = Image.new('RGBA', (HUD_WIDTH * SCALE, HUD_HEIGHT * SCALE))
    draw = ImageDraw.Draw(image)

    def box(value):
        return tuple(round(v * SCALE) for v in value)

    def rounded(bounds, fill, radius=7, outline='border'):
        color = colors[fill] if isinstance(fill, str) else fill
        draw.rounded_rectangle(box(bounds), radius=radius * SCALE,
            fill=(*color, _HUD_ALPHA), outline=(*colors[outline], _HUD_ALPHA), width=SCALE)

    def text(value, bounds, *, color='foreground', font='body', centered=False):
        value = str(value)
        key = (font, font == 'metric')
        if key not in _FONTS:
            _FONTS[key] = _font(FONT_SIZES[font], numeric=font == 'metric')
        face = _FONTS[key]
        left, top, right, bottom = box(bounds)
        while value and draw.textlength(value, font=face) > right - left:
            value = value[:-2].rstrip('…') + '…' if len(value) > 2 else ''
        if not value:
            return
        extent = draw.textbbox((0, 0), value, font=face)
        x = left + ((right - left - draw.textlength(value, font=face)) / 2 if centered else 0)
        y = top + (bottom - top - (extent[3] - extent[1])) / 2 - extent[1]
        draw.text((round(x), round(y)), value, font=face, fill=(*colors[color], 255))

    def line(points, color='muted_foreground', width=1.3):
        draw.line([box(point) for point in points], fill=(*colors[color], 255),
                  width=max(1, round(width * SCALE)), joint='curve')

    def ellipse(bounds, color='muted_foreground', fill=False, width=1.2):
        draw.ellipse(box(bounds), fill=(*colors[color], 255) if fill else None,
                     outline=(*colors[color], 255), width=round(width * SCALE))

    rounded((.5, .5, HUD_WIDTH - .5, HUD_HEIGHT - .5), 'background', radius=12)
    text(state.route_title, (8, 6, 220, 29), font='title')
    x, y, w, h = BUTTON_RECT
    action = 'destructive' if state.action == 'stop' else 'primary'
    rounded((x, y, x+w, y+h), _blend_rgb(colors[action], colors['background'], .16))
    text(state.button_text, (x, y, x+w, y+h), color=action, font='small', centered=True)
    x, y, w, h = MINIMAP_RECT
    rounded((x, y, x+w, y+h), 'card')
    minimap = project_minimap(state)
    for path in minimap.paths:
        if len(path) > 1:
            line(path, width=1.4)
        elif path:
            px, py = path[0]
            ellipse((px-1.5, py-1.5, px+1.5, py+1.5))
    if minimap.target is not None:
        px, py = minimap.target
        ellipse((px-4, py-4, px+4, py+4), 'primary', width=1.7)
    if minimap.position is not None:
        px, py = minimap.position
        ellipse((px-3.5, py-3.5, px+3.5, py+3.5), 'warning', fill=True)
    elif not minimap.paths:
        text('等待定位', (x, y, x+w, y+h), font='small', color='muted_foreground', centered=True)
    status = ('warning' if state.info or state.paused or state.stop_only else
              'primary' if state.running else 'muted_foreground')
    ellipse((181, 39, 185, 43), status, fill=True)
    text(state.info or state.status, (190, 32, 274, 51), color=status, font='small')
    ellipse((179, 60, 188, 69))
    text(f'{state.passed_waypoints}/{state.total_waypoints}', (196, 53, 274, 78), font='metric')
    line([(179, 92), (182, 85), (188, 92), (191, 85)])
    text(f'{state.remaining_routes}/{state.total_routes}', (196, 78, 274, 103), font='metric')
    ellipse((178, 112, 191, 125))
    line([(184, 114), (184, 119), (188, 121)])
    text(state.task_eta, (196, 104, 274, 133), font='body')
    return image.resize((HUD_WIDTH, HUD_HEIGHT), Image.Resampling.LANCZOS)
