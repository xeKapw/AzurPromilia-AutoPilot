"""扫描检测素材的显式私有目录约定；仅读取图片，不连接游戏。"""
from pathlib import Path
import cv2
import numpy as np

CORE_ICON = 'special_kibo_core8_source.png'
ARROW_MASK = 'bigmap_arrow_south_mask.png'


def read_image(path, flags=cv2.IMREAD_UNCHANGED):
    """通过字节解码支持Windows中文目录，不以打包目录替代用户目录。"""
    try:
        return cv2.imdecode(np.fromfile(Path(path), dtype=np.uint8), flags)
    except (OSError, ValueError, cv2.error):
        return None


def inspect_detection_assets(data_root):
    directory = Path(data_root).resolve() / 'assets/map'
    core = read_image(directory / CORE_ICON)
    mask = read_image(directory / ARROW_MASK, cv2.IMREAD_GRAYSCALE)
    core_ok = core is not None and core.shape == (8, 8, 3) and core.dtype == np.uint8
    mask_ok = (mask is not None and mask.ndim == 2 and mask.dtype == np.uint8
               and 3 <= min(mask.shape) <= max(mask.shape) <= 256 and bool(np.any(mask)))
    return [
        {'key': 'special_icon_template', 'ok': bool(core_ok),
         'detail': str(directory / CORE_ICON) if core_ok else '特殊图标模板缺失/无效，要求8×8三通道BGR：' + str(directory / CORE_ICON)},
        {'key': 'bigmap_arrow_mask', 'ok': bool(mask_ok),
         'detail': str(directory / ARROW_MASK) if mask_ok else '大地图箭头mask缺失/无效：' + str(directory / ARROW_MASK)},
    ]


def require_detection_assets(data_root):
    failed = [row['detail'] for row in inspect_detection_assets(data_root) if not row['ok']]
    if failed:
        raise ValueError('扫描识别素材不可用：' + '；'.join(failed))
    return True
