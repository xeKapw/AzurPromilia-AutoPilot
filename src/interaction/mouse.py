"""客户区鼠标原语与单步瞄准。

前台切换由 foreground 模块确认；此处只负责坐标、位移采样和成对事件。
后台是否允许调用物理输入仍由任务入口决定。
"""

# 按当前调用合同提供物理鼠标能力，前台确认与生命周期守卫分别负责。

from contextlib import contextmanager
import ctypes
import ctypes.wintypes
import math
import time

import win32gui

from src.interaction.foreground import force_foreground

user32 = ctypes.windll.user32
MOUSEEVENTF_MOVE = 0x0001
_BUTTON_FLAGS = {
    "left": (0x0002, 0x0004),
    "right": (0x0008, 0x0010),
}


@contextmanager
def _cursor_position(hwnd, x, y):
    """临时借用光标；定位、等待或回调抛错时均归还原位置。"""
    saved = ctypes.wintypes.POINT()
    if not user32.GetCursorPos(ctypes.byref(saved)):
        raise OSError("无法读取光标位置")
    original = saved.x, saved.y
    try:
        point = win32gui.ClientToScreen(hwnd, (x, y))
        user32.SetCursorPos(*point)
        yield
    finally:
        user32.SetCursorPos(*original)


def run_at_window_pos(hwnd, func, x, y, sleep_time=0.5, *args, **kwargs):
    """在客户区指定位置调用回调，两侧等待完成或异常后恢复光标。"""
    with _cursor_position(hwnd, x, y):
        time.sleep(sleep_time)
        func(*args, **kwargs)
        time.sleep(sleep_time)


def smooth_drag(hwnd, start, end, duration=0.12):
    """按时长分配 60Hz 帧预算并同步插值；按键所有权仍属于调用者。

    位置取决于单调时钟的实际进度，使用平滑起止插值。迟到帧跳过，
    不补发过时采样；最终提交精确终点，等待不叠加系统调用耗时。
    """
    origin = win32gui.ClientToScreen(hwnd, start)
    target = win32gui.ClientToScreen(hwnd, end)
    started = time.monotonic()
    user32.SetCursorPos(*origin)
    if duration > 0:
        frames = max(1, math.ceil(duration * 60))
        for frame in range(1, frames):
            remaining = started + duration * frame / frames - time.monotonic()
            if remaining <= 0:
                continue
            time.sleep(remaining)
            progress = min(1.0, max(0.0, (time.monotonic() - started) / duration))
            if progress >= 1:
                break
            weight = progress * progress * (3 - 2 * progress)
            user32.SetCursorPos(
                round(origin[0] + (target[0] - origin[0]) * weight),
                round(origin[1] + (target[1] - origin[1]) * weight),
            )
        remaining = started + duration - time.monotonic()
        if remaining > 0:
            time.sleep(remaining)
    user32.SetCursorPos(*target)


def click_down(hwnd, x, y, key="left"):
    """移到客户区目标并按下左键或右键。"""
    user32.SetCursorPos(*win32gui.ClientToScreen(hwnd, (x, y)))
    flags = _BUTTON_FLAGS.get(key)
    if flags is not None:
        user32.mouse_event(flags[0], 0, 0, 0, 0)


def click_up(hwnd, key="left"):
    """释放指定按键；hwnd 保留以兼容成对调用接口。"""
    flags = _BUTTON_FLAGS.get(key)
    if flags is not None:
        user32.mouse_event(flags[1], 0, 0, 0, 0)


def native_click(key="left"):
    """原地物理单击，等待中断也释放；非 left 沿用右键语义。"""
    down, up = _BUTTON_FLAGS.get(key, _BUTTON_FLAGS["right"])
    user32.mouse_event(down, 0, 0, 0, 0)
    try:
        time.sleep(0.02)
    finally:
        user32.mouse_event(up, 0, 0, 0, 0)


def _emit_delta_steps(dx, dy, steps, delay):
    """按累计目标取整，再发送相邻差值；误差不随步数积累。"""
    total = round(dx), round(dy)
    count = max(1, steps)
    previous = (0, 0)
    for index in range(1, count + 1):
        target = (round(total[0] * index / count),
                  round(total[1] * index / count))
        user32.mouse_event(MOUSEEVENTF_MOVE,
                           target[0] - previous[0], target[1] - previous[1], 0, 0)
        previous = target
        if delay > 0:
            time.sleep(delay)


def active_and_send_mouse_delta(hwnd, dx=1, dy=1, activate=True,
                                only_activate=False, delay=0.005, steps=5) -> bool:
    """按需确认前台后发送位移；仅激活不位移，激活失败也不位移。

    activate=False 表示调用者已负责前台检查。返回值严格为 bool；
    派发异常向上传播，由拥有输入生命周期的调用者清理。
    """
    if activate or only_activate:
        try:
            if not hwnd or not win32gui.IsWindow(hwnd):
                return False
            if not force_foreground(hwnd):
                return False
        except Exception:
            return False
    if not only_activate:
        _emit_delta_steps(dx, dy, steps, delay)
    return True


def calc_direction_step(from_pos, to_pos, max_step=100, min_step=5,
                        slow_radius=200, deadzone=8):
    """死区外线性增加步长，到 slow_radius 达到上限，且不越过目标。

    min_step 是死区外的起始响应；整数像素取整只在最终分量上执行。
    """
    delta = to_pos[0] - from_pos[0], to_pos[1] - from_pos[1]
    distance = math.hypot(*delta)
    if distance <= deadzone or distance == 0:
        return 0, 0
    maximum = max(0, max_step)
    minimum = min(maximum, max(0, min_step))
    ramp_width = slow_radius - deadzone
    ratio = min(1.0, (distance - deadzone) / ramp_width) if ramp_width > 0 else 1.0
    length = min(distance, minimum + (maximum - minimum) * ratio)
    return round(delta[0] * length / distance), round(delta[1] * length / distance)


def move_to_target_once(hwnd, ocr_obj, screen_center_func,
                        max_step=100, min_step=20, slow_radius=200, deadzone=4):
    """推进至识别框中心；无目标返回 None，死区返回零位移，派发失败返回 False。"""
    if ocr_obj is None:
        return None
    target = (ocr_obj.x + ocr_obj.width // 2,
              ocr_obj.y + ocr_obj.height // 2)
    delta = calc_direction_step(screen_center_func(), target, max_step, min_step,
                                slow_radius, deadzone)
    if delta != (0, 0) and not active_and_send_mouse_delta(hwnd, *delta):
        return False
    return delta
