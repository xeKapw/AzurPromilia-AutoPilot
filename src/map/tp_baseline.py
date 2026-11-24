"""只读TP落点先验；保留采集身份，不把历史样本标成当前定位。"""
from copy import deepcopy

VERSION = 'tp-prior-v1'
MAP_HASHES = {'sprout_valley': '6ca421be2bda517be05fef9638bc88d1a4782028409fb14334f16f5c4f062074'}
SAMPLES = {
    'sprout_valley': {
        '1407.2,239.1': {
            'session_id': '623cd7ce10a742c99317216987c654cd',
            'timestamp': 1795266504.96103,
            'actual_player_xy': [1423.4821267162279, 208.71065924136383],
            'heading_deg': 70.,
            'heading_quality': {'source': 'minimap', 'accepted': True, 'detail': '历史小地图朝向；与落点非同帧'},
            'context': {'map_id': 'sprout_valley', 'camera_id': 'manual-fixed-camera',
                'speed_id': 'manual-flight-no-sprint:907:3.2768',
                'calibration_id': '623cd7ce10a742c99317216987c654cd',
                'uncertainty_world': 13.999252848405213, 'capture_timestamp': 549020.9302982,
                'actual_teleport': True, 'route_id': 'rec-05843aad51af-all'},
            'baseline': {'version': VERSION, 'source_kind': 'user_measured_tp_observation',
                'map_id': 'sprout_valley', 'tp_id': '1407.2,239.1', 'samples': 1,
                'consistent': False, 'same_frame_heading': False,
                'map_sha256': MAP_HASHES['sprout_valley'],
                'source_sha256': '2852287c77e19d12cbc44f1bf67426603a1577390ea71594b963cc1cb7d85cec'},
        },
    },
}


def sample(map_id, identity):
    return deepcopy(SAMPLES.get(map_id, {}).get(identity))
