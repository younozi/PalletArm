# -*- coding: utf-8 -*-
"""
GOPT 码垛算法常驻推理服务（stdin/stdout 逐行 JSON 协议）。
不修改原 GOPT-main 源码，仅导入其模型与容器（EMS 候选生成 + 稳定性校验），
为 PalletArm C# 上位机同时提供：
  - 模式 A（plan_batch）：输入一批箱子或随机/切分参数，生成完整标准 PalletScript JSON；
  - 模式 B（plan_next）：输入当前已摆件列表 + 新箱尺寸，实时计算单件最优摆放位姿。

坐标系与协议语义（与 PalletArm.Core.Geometry.PalletGrid 逐字对齐）：
  - (x1, y1, z1) 为箱子底面左前角格坐标（整数，0 起）；
  - l, w, h 为未旋转的原始尺寸（格数）；
  - rot = 0 或 1，rot=1 表示绕竖直 Z 轴旋转 90°（占地 ox=w, oy=l）。
"""

import argparse
import json
import math
import os
import random
import sys
import tempfile
import time
import warnings

warnings.filterwarnings("ignore")
os.environ.setdefault("MPLCONFIGDIR", os.path.join(tempfile.gettempdir(), "palletarm_mpl"))
if hasattr(sys.stdout, "reconfigure"):
    sys.stdout.reconfigure(encoding="utf-8")
if hasattr(sys.stdin, "reconfigure"):
    sys.stdin.reconfigure(encoding="utf-8")
if hasattr(sys.stderr, "reconfigure"):
    sys.stderr.reconfigure(encoding="utf-8")

import numpy as np
import torch
from omegaconf import OmegaConf


def _load_gopt_modules(gopt_dir: str):
    if gopt_dir not in sys.path:
        sys.path.insert(0, gopt_dir)
    import model as gopt_model
    from envs.Packing.container import Container
    from envs.Packing.cutCreator import CuttingBoxCreator
    from envs.Packing.binCreator import RandomBoxCreator
    return gopt_model, Container, CuttingBoxCreator, RandomBoxCreator


class GoptInferenceEngine:
    def __init__(self, gopt_dir: str, checkpoint_path: str, config_path: str = None, device_str: str = "cpu"):
        self.gopt_dir = os.path.abspath(gopt_dir)
        self.checkpoint_path = os.path.abspath(checkpoint_path)
        self.gopt_model, self.Container, self.CuttingBoxCreator, self.RandomBoxCreator = _load_gopt_modules(self.gopt_dir)

        if config_path is None or not config_path.strip():
            config_path = os.path.join(self.gopt_dir, "cfg", "config.yaml")
        self.cfg = OmegaConf.load(config_path)

        if device_str.startswith("cuda") and torch.cuda.is_available():
            self.device = torch.device(device_str)
        else:
            self.device = torch.device("cpu")

        self.k_placement = int(self.cfg.env.k_placement)
        self.scheme = str(self.cfg.env.scheme)
        self.default_container_size = [int(x) for x in self.cfg.env.container_size]

        # 构建仅推理所需的 ShareNet + ActorHead（无需 tianshou/gym/vtk）
        feature_net = self.gopt_model.ShareNet(
            k_placement=self.k_placement,
            box_max_size=max(1, int(max(self.default_container_size) / 2)),
            container_size=self.default_container_size,
            embed_size=int(self.cfg.model.embed_dim),
            num_layers=int(self.cfg.model.num_layers),
            forward_expansion=int(self.cfg.model.forward_expansion),
            heads=int(self.cfg.model.heads),
            dropout=float(self.cfg.model.dropout),
            device=self.device,
            place_gen=self.scheme,
        )
        self.actor = self.gopt_model.ActorHead(
            preprocess_net=feature_net,
            embed_size=int(self.cfg.model.embed_dim),
            padding_mask=bool(self.cfg.model.padding_mask),
            device=self.device,
        ).to(self.device)

        if not os.path.exists(self.checkpoint_path):
            raise FileNotFoundError(f"GOPT 权重文件不存在: {self.checkpoint_path}")

        raw_sd = torch.load(self.checkpoint_path, map_location=self.device, weights_only=False)
        if isinstance(raw_sd, dict) and "model" in raw_sd and isinstance(raw_sd["model"], dict):
            raw_sd = raw_sd["model"]

        actor_sd = {}
        for k, v in raw_sd.items():
            if k.startswith("actor."):
                actor_sd[k[len("actor."):]] = v
        if not actor_sd:
            # 兼容直接保存 ActorHead 权重的情况
            actor_sd = raw_sd

        self.actor.load_state_dict(actor_sd, strict=True)
        self.actor.eval()

    def _set_container_dim(self, container_size):
        dim = [int(container_size[0]), int(container_size[1]), int(container_size[2])]
        if dim[0] <= 0 or dim[1] <= 0 or dim[2] <= 0:
            raise ValueError(f"容器尺寸必须为正整数: {dim}")
        self.actor.preprocess.container_size = dim
        self.actor.preprocess.factor = 1.0 / float(max(dim))
        return dim

    def _build_container_from_placed(self, container_size, placed_items, can_rotate=True):
        dim = self._set_container_dim(container_size)
        container = self.Container(dim[0], dim[1], dim[2], rotation=can_rotate)
        for it in (placed_items or []):
            l = int(round(float(it["l"])))
            w = int(round(float(it["w"])))
            h = int(round(float(it["h"])))
            x1 = int(round(float(it["x1"])))
            y1 = int(round(float(it["y1"])))
            z1 = int(round(float(it["z1"])))
            rot = int(it.get("rot", 0))
            sx, sy = (w, l) if rot == 1 else (l, w)
            # 直接写入已放置状态（与现场已摆件严格对齐）
            from envs.Packing.box import Box
            box_obj = Box(sx, sy, h, x1, y1, z1)
            container.boxes.append(box_obj)
            container.rot_flags.append(rot)
            container.heightmap = container.update_heightmap(container.heightmap, box_obj)
            container.height = max(container.height, z1 + h)
        return container, dim

    def _choose_action(self, container, box_lwh, deterministic=True):
        """对当前 container + box_lwh=[l,w,h] 执行一次 GOPT 推理，返回 (placed, x1, y1, z1, rot, reason)."""
        l, w, h = int(box_lwh[0]), int(box_lwh[1]), int(box_lwh[2])
        if l <= 0 or w <= 0 or h <= 0:
            return False, 0, 0, 0, 0, f"箱子格尺寸必须为正整数: ({l},{w},{h})"

        if self.scheme == "EMS":
            placements, mask = container.candidate_from_EMS([l, w, h], self.k_placement)
        elif self.scheme == "EP":
            placements, mask = container.candidate_from_EP([l, w, h], self.k_placement)
        else:
            placements, mask = container.candidate_from_EMS([l, w, h], self.k_placement)

        mask_flat = mask.reshape(-1)
        if int(mask_flat.sum()) == 0:
            return False, 0, 0, 0, 0, "当前垛盘无满足稳定性和边界约束的可用空间"

        cand_width = 6 if self.scheme == "EMS" else 3
        candidates = np.zeros((self.k_placement, cand_width), dtype=np.int32)
        if len(placements) > 0:
            n = min(len(placements), self.k_placement)
            candidates[0:n] = placements[0:n]

        size_pair = np.array([l, w, h, w, l, h], dtype=np.int32)
        obs_vec = np.concatenate((
            container.heightmap.reshape(-1),
            size_pair,
            candidates.reshape(-1),
        )).astype(np.float32)

        obs_batch = _SimpleObs(
            obs=obs_vec[np.newaxis, :],
            mask=mask_flat[np.newaxis, :].astype(np.float32),
        )

        with torch.no_grad():
            logits, _ = self.actor(obs_batch)
            mask_t = torch.as_tensor(mask_flat, dtype=torch.bool, device=logits.device).unsqueeze(0)
            masked_logits = torch.where(mask_t, logits, torch.tensor(-1e18, device=logits.device))
            if deterministic:
                act = int(torch.argmax(masked_logits, dim=-1).item())
            else:
                probs = torch.softmax(masked_logits, dim=-1)
                act = int(torch.multinomial(probs, num_samples=1).item())

        rot = 0 if act < self.k_placement else 1
        cand_idx = act % self.k_placement
        cand = candidates[cand_idx]
        x1, y1 = int(cand[0]), int(cand[1])

        sx, sy = (w, l) if rot == 1 else (l, w)
        # 用 check_box 精确复核实际底面层 z1（杜绝高度图台阶引起的穿模）
        real_z1 = int(container.check_box([sx, sy, h], [x1, y1]))
        if real_z1 < 0:
            # 兜底：若最高分候选因 check_box/check_box_ems 差异未过，遍历其余有效候选
            valid_indices = np.where(mask_flat > 0)[0]
            sorted_valid = sorted(
                valid_indices,
                key=lambda idx: float(masked_logits[0, idx].item()),
                reverse=True,
            )
            found = False
            for alt_act in sorted_valid:
                alt_rot = 0 if alt_act < self.k_placement else 1
                alt_cand = candidates[alt_act % self.k_placement]
                ax, ay = int(alt_cand[0]), int(alt_cand[1])
                asx, asy = (w, l) if alt_rot == 1 else (l, w)
                az = int(container.check_box([asx, asy, h], [ax, ay]))
                if az >= 0:
                    x1, y1, real_z1, rot = ax, ay, az, alt_rot
                    found = True
                    break
            if not found:
                return False, 0, 0, 0, 0, "所有候选位置均未通过稳定性/边界复核"

        ok = container.place_box([l, w, h], [x1, y1, real_z1], rot)
        if not ok:
            return False, 0, 0, 0, 0, "container.place_box 返回失败"

        return True, x1, y1, real_z1, rot, ""

    def _normalize_box_to_grid(self, box, units: str, cell_mm: float):
        l, w, h = float(box[0]), float(box[1]), float(box[2])
        if units == "mm":
            if cell_mm <= 0:
                raise ValueError("cellMm 必须为正数")
            gl = max(1, int(round(l / cell_mm)))
            gw = max(1, int(round(w / cell_mm)))
            gh = max(1, int(round(h / cell_mm)))
            return [gl, gw, gh]
        return [int(round(l)), int(round(w)), int(round(h))]

    def _generate_boxes(self, dim, gen_cfg):
        mode = str(gen_cfg.get("mode", "random")).lower()
        count = int(gen_cfg.get("count", 30))
        seed = int(gen_cfg.get("seed", 5))
        random.seed(seed)
        np.random.seed(seed)

        box_small = max(1, int(max(dim) / 10))
        box_big = max(box_small, int(max(dim) / 2))
        box_size_set = [
            (i, j, k)
            for i in range(box_small, box_big + 1, box_small)
            for j in range(box_small, box_big + 1, box_small)
            for k in range(box_small, box_big + 1, box_small)
        ]

        if mode == "cut":
            low_up = [box_small, box_small, box_small, box_big, box_big, box_big]
            creator = self.CuttingBoxCreator(tuple(dim), low_up, True)
            boxes = []
            for _ in range(count):
                b = creator.preview(1)[0]
                boxes.append([int(b[0]), int(b[1]), int(b[2])])
                creator.drop_box()
                creator.generate_box_size()
            return boxes
        else:
            return [[int(x) for x in random.choice(box_size_set)] for _ in range(count)]

    def handle_plan_batch(self, req: dict) -> dict:
        t0 = time.perf_counter()
        container_size = req.get("container", self.default_container_size)
        cell_mm = float(req.get("cellMm", 100.0))
        name = str(req.get("name", "gopt_plan"))
        units = str(req.get("units", "grid")).lower()
        deterministic = bool(req.get("deterministic", True))
        stop_on_full = bool(req.get("stopOnFull", False))
        can_rotate = bool(req.get("enableRotation", True))

        dim = self._set_container_dim(container_size)
        container = self.Container(dim[0], dim[1], dim[2], rotation=can_rotate)

        raw_boxes = req.get("boxes")
        if raw_boxes is None and "generate" in req:
            grid_boxes = self._generate_boxes(dim, req["generate"])
        elif raw_boxes is not None:
            grid_boxes = [self._normalize_box_to_grid(b, units, cell_mm) for b in raw_boxes]
        else:
            raise ValueError("plan_batch 必须提供 boxes 或 generate 参数")

        items = []
        rejected = []
        for src_idx, box_lwh in enumerate(grid_boxes, start=1):
            placed, x1, y1, z1, rot, reason = self._choose_action(container, box_lwh, deterministic=deterministic)
            if not placed:
                rejected.append({"sourceIndex": src_idx, "box": box_lwh, "reason": reason})
                if stop_on_full:
                    break
                continue
            items.append({
                "index": len(items) + 1,
                "l": int(box_lwh[0]),
                "w": int(box_lwh[1]),
                "h": int(box_lwh[2]),
                "x1": int(x1),
                "y1": int(y1),
                "z1": int(z1),
                "rot": int(rot),
            })

        elapsed_ms = (time.perf_counter() - t0) * 1000.0
        vol_ratio = float(container.get_volume_ratio()) if len(container.boxes) > 0 else 0.0
        return {
            "ok": True,
            "script": {
                "name": name,
                "container": {"L": dim[0], "W": dim[1], "H": dim[2]},
                "cellMm": cell_mm,
                "items": items,
            },
            "stats": {
                "requested": len(grid_boxes),
                "placed": len(items),
                "rejected": len(rejected),
                "volumeRatio": round(vol_ratio, 6),
                "maxHeight": int(np.max(container.heightmap)) if container.heightmap.size > 0 else 0,
                "elapsedMs": round(elapsed_ms, 2),
            },
            "rejectedItems": rejected,
        }

    def handle_plan_next(self, req: dict) -> dict:
        t0 = time.perf_counter()
        container_size = req.get("container", self.default_container_size)
        cell_mm = float(req.get("cellMm", 100.0))
        units = str(req.get("units", "grid")).lower()
        deterministic = bool(req.get("deterministic", True))
        can_rotate = bool(req.get("enableRotation", True))
        placed_items = req.get("placed", [])
        raw_box = req.get("box")
        if raw_box is None or len(raw_box) != 3:
            raise ValueError("plan_next 必须提供 3 元素 box: [l, w, h]")

        box_lwh = self._normalize_box_to_grid(raw_box, units, cell_mm)
        container, dim = self._build_container_from_placed(container_size, placed_items, can_rotate=can_rotate)

        placed, x1, y1, z1, rot, reason = self._choose_action(container, box_lwh, deterministic=deterministic)
        elapsed_ms = (time.perf_counter() - t0) * 1000.0
        vol_ratio = float(container.get_volume_ratio()) if len(container.boxes) > 0 else 0.0
        max_h = int(np.max(container.heightmap)) if container.heightmap.size > 0 else 0

        if not placed:
            return {
                "ok": True,
                "placed": False,
                "reason": reason,
                "volumeRatio": round(vol_ratio, 6),
                "maxHeight": max_h,
                "elapsedMs": round(elapsed_ms, 2),
            }

        return {
            "ok": True,
            "placed": True,
            "item": {
                "index": len(placed_items) + 1,
                "l": int(box_lwh[0]),
                "w": int(box_lwh[1]),
                "h": int(box_lwh[2]),
                "x1": int(x1),
                "y1": int(y1),
                "z1": int(z1),
                "rot": int(rot),
            },
            "volumeRatio": round(vol_ratio, 6),
            "maxHeight": max_h,
            "elapsedMs": round(elapsed_ms, 2),
        }


class _SimpleObs:
    """轻量对象，满足 GOPT ActorHead.forward 对 obs.obs / obs.mask 的属性访问。"""
    def __init__(self, obs, mask):
        self.obs = obs
        self.mask = mask


def _write_json(obj: dict):
    sys.stdout.write(json.dumps(obj, ensure_ascii=False) + "\n")
    sys.stdout.flush()


def main():
    parser = argparse.ArgumentParser(description="PalletArm GOPT 码垛推理服务")
    parser.add_argument("--gopt-dir", required=True, help="GOPT-main 源码目录")
    parser.add_argument("--checkpoint", required=True, help="训练好的 GOPT .pth 权重路径")
    parser.add_argument("--config", default="", help="可选：GOPT config.yaml 路径")
    parser.add_argument("--device", default="cpu", help="cpu 或 cuda:0")
    parser.add_argument("--self-test", action="store_true", help="运行内置自检后退出")
    args = parser.parse_args()

    try:
        engine = GoptInferenceEngine(
            gopt_dir=args.gopt_dir,
            checkpoint_path=args.checkpoint,
            config_path=args.config or None,
            device_str=args.device,
        )
    except Exception as ex:
        _write_json({"ok": False, "ready": False, "error": str(ex)})
        sys.exit(1)

    if args.self_test:
        res_a = engine.handle_plan_batch({
            "name": "self_test_batch",
            "container": [10, 10, 10],
            "cellMm": 100,
            "generate": {"mode": "random", "count": 25, "seed": 5},
            "stopOnFull": True,
        })
        res_b = engine.handle_plan_next({
            "container": [10, 10, 10],
            "cellMm": 100,
            "placed": res_a["script"]["items"][:2],
            "box": [3, 4, 2],
        })
        _write_json({"selfTest": True, "modeA": res_a["stats"], "modeB": res_b})
        return

    _write_json({
        "ok": True,
        "ready": True,
        "device": str(engine.device),
        "scheme": engine.scheme,
        "kPlacement": engine.k_placement,
        "defaultContainer": engine.default_container_size,
    })

    for raw_line in sys.stdin:
        line = raw_line.lstrip("\ufeff").strip()
        if not line:
            continue
        try:
            req = json.loads(line)
            cmd = str(req.get("cmd", "")).lower()
            if cmd == "ping":
                _write_json({"ok": True, "ready": True, "device": str(engine.device)})
            elif cmd == "plan_batch":
                _write_json(engine.handle_plan_batch(req))
            elif cmd == "plan_next":
                _write_json(engine.handle_plan_next(req))
            elif cmd == "shutdown":
                _write_json({"ok": True, "bye": True})
                break
            else:
                _write_json({"ok": False, "error": f"未知命令: {cmd}"})
        except Exception as ex:
            _write_json({"ok": False, "error": str(ex)})


if __name__ == "__main__":
    main()
