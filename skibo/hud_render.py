"""小型HUD离屏抗锯齿绘制；纯图片，不创建窗口或游戏输入。"""
import math
from pathlib import Path

from PIL import Image, ImageDraw, ImageFont

from skibo.hud_model import (HUD_WIDTH, HUD_XYZ_SHIFT, BUTTON_RECT, MINIMAP_RECT,
                             project_minimap, heading_chevron)

SCALE = 3
FONT_SIZES = dict(small=12, body=13, title=14, metric=17)
# 右侧三行指标（计数/线路/剩余时间）按实际墨迹对齐，而不是按槽位框：
# 三枚图标墨迹 bbox 左缘同为 178、右缘同为 190（视觉宽度 12）；
# 垂直中心对齐各自行文字墨迹中心；图标墨迹右缘到文字框左缘 196 固定 6px。
METRIC_ICON_INK_LEFT = 178
METRIC_ICON_INK_RIGHT = 190
METRIC_TEXT_LEFT = 196
# 三行等距排布：垂直中心 65 / 91 / 117，行距统一 26px，避免上两行与倒计时行间距不齐。
METRIC_ICON_CENTERS = (65.0, 91.0, 117.0)


def _font(size, *, numeric=False):
    directory = Path('C:/Windows/Fonts')
    # 始终优先中文字体，避免 metric 字段含「点」「动作」等中文时出现框框字。
    names = ('msyhbd.ttc', 'msyh.ttc', 'simhei.ttf', 'seguisb.ttf')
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
    image = Image.new('RGBA', (HUD_WIDTH * SCALE, state.height * SCALE))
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

    def route_icon(center):
        """lucide route 矢量：左下空心圆 + 右上空心圆 + S 形连线，墨迹恰好 178..190。"""
        left, right = METRIC_ICON_INK_LEFT, METRIC_ICON_INK_RIGHT
        scale = (right - left) / 20.0  # 24 视箱中图标横跨 x=2..22 共 20 单位

        def point(x, y):
            return left + (x - 2.) * scale, center + (y - 12.) * scale

        def ring(cx, cy, outer=4.):
            ellipse((*point(cx - outer, cy - outer), *point(cx + outer, cy + outer)),
                    width=1.6)
        ring(6., 19.)   # 左下空心圆
        ring(18., 5.)   # 右上空心圆
        path = [point(9., 19.), point(17.5, 19.)]
        for step in range(1, 13):   # 右凸半圆：底部圆心右侧向上收回到中线
            angle = math.pi * step / 12
            path.append(point(17.5 + 3.5 * math.sin(angle), 15.5 + 3.5 * math.cos(angle)))
        path.append(point(6.5, 12.))
        for step in range(1, 13):   # 左凸半圆：反向绕到顶部圆心左侧
            angle = math.pi * step / 12
            path.append(point(6.5 - 3.5 * math.sin(angle), 8.5 + 3.5 * math.cos(angle)))
        path.append(point(15., 5.))
        line(path, width=1.6)

    def flag_icon(center):
        """旗杆 + 三角旗 + 底部圆点；墨迹左缘 178、右缘 190，垂直中心 center。"""
        left, right = METRIC_ICON_INK_LEFT, METRIC_ICON_INK_RIGHT
        top = center - 9.5
        pole = left + 2.5
        line([(pole, top), (pole, top + 16)], width=1.2)
        draw.polygon([tuple(round(v * SCALE) for v in point)
                      for point in ((pole, top), (right + .8, top + 4), (pole, top + 8))],
                     fill=(*colors['muted_foreground'], 255))
        ellipse((left, top + 14, left + 5, top + 19), fill=True)  # 底部圆点：旗杆立在这个点位上

    def clock_icon(center):
        """时间：12px 圆环 + 指针；墨迹左缘 178、右缘 190，垂直中心 center。"""
        left = METRIC_ICON_INK_LEFT
        ellipse((left, center - 6, left + 12, center + 6))
        line([(left + 6, center - 3), (left + 6, center + 1), (left + 9, center + 2)], width=1.2)

    rounded((.5, .5, HUD_WIDTH - .5, state.height - .5), 'background', radius=12)
    text(state.route_title, (8, 6, 220, 29), font='title')
    if state.action:
        x, y, w, h = BUTTON_RECT
        action = 'destructive' if state.action != 'start' else 'primary'
        rounded((x, y, x+w, y+h), _blend_rgb(colors[action], colors['background'], .16))
        text(state.button_text, (x, y, x+w, y+h), color=action, font='small', centered=True)
    x, y, w, h = state.minimap_rect
    rounded((x, y, x+w, y+h), 'card')
    minimap = project_minimap(state, state.minimap_rect)
    for path in minimap.paths:
        if len(path) > 1:
            line(path, width=1.4)
        elif path:
            px, py = path[0]
            ellipse((px-1.5, py-1.5, px+1.5, py+1.5))
    # 巡航态航点只画小圆点：不编号、不插旗，当前点位同样是圆点。
    if not state.recording_id and not state.coordinates_only:
        for point in minimap.waypoints:
            if point is None:
                continue
            px, py = point
            ellipse((px-1.6, py-1.6, px+1.6, py+1.6), fill=True)
    if minimap.position is not None:
        px, py = minimap.position
        arrow = heading_chevron(minimap.position, state.heading)
        if arrow:
            line(arrow, 'warning', width=2.)
        else:
            ellipse((px-3.5, py-3.5, px+3.5, py+3.5), 'warning', fill=True)
    elif not minimap.paths:
        text('等待定位', (x, y, x+w, y+h), font='small', color='muted_foreground', centered=True)
    if state.coordinates_only:
        text('当前坐标', (180, 33, 274, 51), font='small', color='muted_foreground')
        if state.position is not None:
            text(f'X {state.position[0]:.1f}', (180, 53, 274, 75), font='body')
            text(f'Y {state.position[1]:.1f}', (180, 77, 274, 99), font='body')
        else:
            text(state.coordinate_text, (180, 56, 274, 82), font='body')
    if state.recording_id or state.coordinates_only:
        guide_color = 'primary' if state.guide in ('常驻坐标已同步', '常驻扫描中') else 'warning'
        text(state.guide, (8, 109, 274, 133), font='small', color=guide_color)
    if state.coordinates_only:
        return image.resize((HUD_WIDTH, state.height), Image.Resampling.LANCZOS)
    # show_xyz 时状态行与三行指标统一下移，给标题下方的实时 XYZ 行让位。
    lift = HUD_XYZ_SHIFT if state.show_xyz else 0
    if state.show_xyz:
        # X/Y 用小字 muted_foreground，Z 用 metric 字号 primary 色，高度值视觉上明显突出。
        position = state.position
        xy_text = (f'X {position[0]:.1f}  Y {position[1]:.1f}'
                   if position is not None else 'X —  Y —')
        z_text = f'Z {state.pos_z:.1f}' if state.pos_z is not None else 'Z —'
        small_key = ('small', False)
        if small_key not in _FONTS:
            _FONTS[small_key] = _font(FONT_SIZES['small'])
        # Z 紧跟 X/Y 墨迹留 8px；坐标过长时截断 X/Y，保证 Z 始终完整可见。
        z_left = min(8 + draw.textlength(xy_text, font=_FONTS[small_key]) / SCALE + 8, 150)
        text(xy_text, (8, 32, z_left - 6, 53), font='small', color='muted_foreground')
        text(z_text, (z_left, 32, 274, 53), font='metric', color='primary')
    status = ('warning' if state.info or state.paused or state.stop_only else
              'primary' if state.running else 'muted_foreground')
    ellipse((181, 39 + lift, 185, 43 + lift), status, fill=True)
    text(state.info or state.status, (190, 32 + lift, 274, 51 + lift), color=status, font='small')
    # 三行图标按墨迹对齐：左缘 178、右缘 190，垂直中心对齐各自行文字墨迹中心。
    flag_icon(METRIC_ICON_CENTERS[0] + lift)
    text(state.point_metric, (METRIC_TEXT_LEFT, 52 + lift, 274, 78 + lift), font='metric')
    route_icon(METRIC_ICON_CENTERS[1] + lift)
    text(state.route_metric, (METRIC_TEXT_LEFT, 78 + lift, 274, 104 + lift), font='metric')
    if not state.recording_id:
        clock_icon(METRIC_ICON_CENTERS[2] + lift)
        # task_eta 是剩余时间粗估；「剩余约X分钟」较宽，用 small 字号并放宽右界避免省略号。
        text(state.task_eta, (METRIC_TEXT_LEFT, 104 + lift, 279, 130 + lift), font='small')
    return image.resize((HUD_WIDTH, state.height), Image.Resampling.LANCZOS)
