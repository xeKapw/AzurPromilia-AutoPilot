"""项目传送点坐标与只读搜索先验；不保存本机运行身份或时间。"""

# 坐标摘自项目维护的 felis / sprout_valley 地图定义，单位为世界单位。
TP_COORDINATES = {
    'felis': (
        (-554.7, 2033.8), (-1177.1, 694.5), (-1646.2, -938.1), (159.9, -1671.2),
        (160.3, -83.2), (-2171.5, 2202.3), (-2592.3, -532.5), (-2425.7, -1675.0),
        (1053.3, -2369.2), (435.6, 1921.7), (-720.5, 2895.0), (-758.3, -2476.8),
    ),
    'sprout_valley': (
        (-929.7, -2179.9), (1106.1, -1186.6), (-1587.8, -51.1), (1687.3, -244.8),
        (-312.1, 1952.9), (-1431.5, -1158.0), (-117.3, -2133.9), (359.6, -1134.0),
        (1407.2, 239.1), (436.7, 2180.8), (-1640.8, 1658.5),
    ),
}

# 同一个先验仅去除采集元数据，保留版本，以免复活用户已作废的条目。
VERSION = 'tp-prior-v1'
MAP_HASHES = {'sprout_valley': '6ca421be2bda517be05fef9638bc88d1a4782028409fb14334f16f5c4f062074'}
_LANDING_PRIORS = {('sprout_valley', '1407.2,239.1'): ((1423.5, 208.7), 70., 14.1)}


def sample(map_id, identity):
    prior = _LANDING_PRIORS.get((map_id, identity))
    if prior is None:
        return None
    point, heading, uncertainty = prior
    return dict(actual_player_xy=list(point), heading_deg=heading,
                context=dict(camera_id='manual-fixed-camera', uncertainty_world=uncertainty),
                baseline=dict(version=VERSION, source_kind='builtin_search_prior',
                              map_id=map_id, tp_id=identity, samples=1, consistent=False,
                              same_frame_heading=False, map_sha256=MAP_HASHES[map_id]))
