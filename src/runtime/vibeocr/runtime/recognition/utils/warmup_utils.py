"""为 OCRService 提供预热图片。"""

import io
import logging

_logger = logging.getLogger(__name__)

# 预热用的测试图片数据（200x50 白色背景）
# 这是一个简单的 PNG 图片数据，避免重复创建
_WARMUP_IMAGE_DATA: bytes | None = None


def get_warmup_image() -> bytes | None:
    """获取预热测试图片数据

    返回一个 200x50 像素的白色 PNG 图片，
    用于触发模型加载和 CUDA 上下文初始化。

    Returns:
        PNG 格式的图像数据（bytes）
    """
    global _WARMUP_IMAGE_DATA

    if _WARMUP_IMAGE_DATA is not None:
        return _WARMUP_IMAGE_DATA

    try:
        from PIL import Image

        # 创建 200x50 的白色测试图片
        img = Image.new("RGB", (200, 50), color="white")

        # 添加一些简单的灰度纹理（模拟文字区域）
        from PIL import ImageDraw

        draw = ImageDraw.Draw(img)
        for i in range(0, 200, 20):
            draw.line([(i, 10), (i + 10, 40)], fill="gray", width=2)

        buffer = io.BytesIO()
        img.save(buffer, format="PNG")
        _WARMUP_IMAGE_DATA = buffer.getvalue()

        _logger.debug(f"创建预热测试图片: {len(_WARMUP_IMAGE_DATA)} 字节")
        return _WARMUP_IMAGE_DATA

    except Exception as e:
        _logger.error(f"创建预热图片失败: {e}")
        return None  # PIL 不可用时返回 None，调用方需处理
