"""特殊奇波识别模型切换状态；实验模型 IR 缺失时回退现有模型。

只 stat 模型文件，不加载权重、不初始化推理。
"""
from __future__ import annotations

from pathlib import Path

PREFERENCE_KEY = 'special_icon_model'
EXISTING = 'existing'
EXPERIMENTAL = 'experimental'
IDS = (EXISTING, EXPERIMENTAL)
EXISTING_WEIGHTS = 'assets/map/special_kibo_cnn.npz'
EXPERIMENTAL_MODEL = 'assets/map/special_kibo_cnn_v2.xml'
EXPERIMENTAL_WEIGHTS = 'assets/map/special_kibo_cnn_v2.bin'
# 实验模型推理管线已接入（src/perception/minimap_icon_v2.py），ready 反映文件就绪。
ADAPTER_READY = True

_DETAILS = {EXISTING: '12,028 参数 · 46KB', EXPERIMENTAL: '21,443,847 参数 · 82MB · 多尺度'}
_LABELS = {EXISTING: '现有模型', EXPERIMENTAL: '新训练模型'}
_FALLBACK_REASON = '实验模型尚未就绪，当前回退现有模型'


def model_status(root, selected, *, program_root=None):
    """返回模型选项与当前生效模型；只 stat 文件，不加载权重。

    ``root`` 是数据根；``program_root`` 是打包后的程序资源根（_internal），
    可选。检测器会先找数据根、再找程序资源根，因此两处任一满足即视为可用；
    实验模型要求 XML/BIN 位于同一根下，和实际加载路径保持一致。
    """
    roots = [Path(root)]
    if program_root is not None:
        program = Path(program_root)
        if program not in roots:
            roots.append(program)
    if selected not in IDS:
        selected = EXISTING
    existing_ready = any((base / EXISTING_WEIGHTS).is_file() for base in roots)
    experimental_ready = any(
        (base / EXPERIMENTAL_MODEL).is_file() and (base / EXPERIMENTAL_WEIGHTS).is_file()
        for base in roots) and ADAPTER_READY
    reasons = {
        EXISTING: '' if existing_ready else '现有模型权重缺失',
        EXPERIMENTAL: '' if experimental_ready else '模型文件或推理管线未就绪',
    }
    options = [
        {'id': model_id, 'label': _LABELS[model_id], 'experimental': model_id == EXPERIMENTAL,
         'ready': ready, 'detail': _DETAILS[model_id], 'reason': reasons[model_id]}
        for model_id, ready in ((EXISTING, existing_ready), (EXPERIMENTAL, experimental_ready))
    ]
    # 只有实验模型文件确实就绪且推理管线已接入时才真正生效；否则明确回退。
    effective = (EXPERIMENTAL if selected == EXPERIMENTAL and experimental_ready
                 else EXISTING)
    return {'selected': selected, 'effective': effective, 'options': options,
            'reason': (_FALLBACK_REASON if selected == EXPERIMENTAL and effective != EXPERIMENTAL
                       else '')}