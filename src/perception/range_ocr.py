"""可选浮标OCR独立实例；不与导航screen判定共用可变模型或锁。"""
from pathlib import Path


class IndependentRangeOCR:
    def __init__(self, *, model_dir, assets_dir):
        self.model_dir = Path(model_dir)
        self.assets_dir = Path(assets_dir)
        self.engine = None
        self.initialized = False

    def initialize(self):
        if not self.initialized:
            from src.core.ocr import OCREngine
            self.initialized = True
            engine = OCREngine(assets_dir=self.assets_dir, model_dir=self.model_dir)
            if engine.initialize():
                self.engine = engine
        return self.engine is not None

    def __call__(self, *, frame, box, threshold=.85, log=False):
        if not self.initialize():
            return []
        return self.engine.ocr(frame, box=box, threshold=threshold)
