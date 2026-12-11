"""OCR evidence from the two fixed label rows of the game's Esc menu."""
from dataclasses import dataclass
import re

import cv2

from src.tasks.screen_state import read_texts


_TOP_REGION = (.65, .057, .952, .088)
_BOTTOM_REGION = (.075, .913, .932, .951)
_WORLD_HOTKEY_REGION = (.73, .88, .985, .986)
_TOP_LABELS = ('任务', '编队', '旅录', '活动', '游记', '观测', '活跃', '奇波', '角色')
_BOTTOM_LABELS = ('帮助', '心得', '家园中枢', '离开家园', '背包', '星临图志', '星源之庭', '成就')
_BOTTOM_ALIASES = {'家园': '离开家园'}
_TOP_PATTERN = re.compile('|'.join(_TOP_LABELS))
_BOTTOM_PATTERN = re.compile('|'.join((*_BOTTOM_LABELS, *_BOTTOM_ALIASES)))
_CHINESE_CHARACTERS = re.compile(r'[^\u3400-\u9fff]+')


@dataclass(frozen=True)
class EscMenuText:
    top: tuple[str, ...] = ()
    bottom: tuple[str, ...] = ()

    @property
    def complete(self) -> bool:
        bottom_slots = {_BOTTOM_ALIASES.get(word, word) for word in self.bottom}
        return all(word in self.top for word in _TOP_LABELS) and bottom_slots.issuperset(_BOTTOM_LABELS)

    @property
    def visible(self) -> bool:
        """Partial menu evidence is enough to delay exit confirmation."""
        return len(self.top) >= 2 or len(self.bottom) >= 2 or bool(self.top and self.bottom)


def _match_labels(readings, labels: re.Pattern, *, aliases: dict[str, str] | None = None) -> tuple[str, ...]:
    matches = {}
    aliases = aliases or {}
    for text, _confidence in readings:
        clean = _CHINESE_CHARACTERS.sub('', text)
        words = labels.findall(clean)
        # OCR can merge adjacent labels. Only accept a box made entirely of labels.
        if ''.join(words) == clean:
            for word in words:
                matches.setdefault(aliases.get(word, word), word)
    return tuple(matches.values())


def read_esc_menu_text(ocr, frame) -> EscMenuText:
    if ocr is None or frame is None or frame.ndim != 3 or frame.shape[2] != 3 or frame.size == 0:
        return EscMenuText()

    def top_ocr(crop):
        # At 1080p the upper labels are roughly 18 pixels high. Enlarge just this strip.
        scale = 1440 / frame.shape[0]
        if scale > 1:
            crop = cv2.resize(crop, None, fx=scale, fy=scale, interpolation=cv2.INTER_CUBIC)
        return ocr(crop)

    return EscMenuText(
        _match_labels(read_texts(top_ocr, frame, _TOP_REGION, min_confidence=.65), _TOP_PATTERN),
        _match_labels(read_texts(ocr, frame, _BOTTOM_REGION, min_confidence=.65), _BOTTOM_PATTERN,
                      aliases=_BOTTOM_ALIASES),
    )


def read_world_action_hotkeys(ocr, frame) -> bool:
    """Check the small key labels underneath the game's world action icons."""
    if ocr is None or frame is None or getattr(frame, 'ndim', 0) != 3:
        return False

    def enlarged_ocr(crop):
        scale = max(1., 1620 / frame.shape[0])
        return ocr(cv2.resize(crop, None, fx=scale, fy=scale, interpolation=cv2.INTER_CUBIC))

    readings = read_texts(enlarged_ocr, frame, _WORLD_HOTKEY_REGION, min_confidence=.70)
    hotkeys = {text.strip().casefold() for text, _ in readings}
    return bool(hotkeys & {'space', 'shift'}) or {'q', 'e', 'r'} <= hotkeys
