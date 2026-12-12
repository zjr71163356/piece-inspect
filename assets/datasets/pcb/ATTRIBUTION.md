# 数据集与模型来源说明

## 1. PCB 样本图像（`assets/datasets/pcb/`）
- 来源：**PKU-Market-PCB (HRIPCB)** — 北京大学人机交互开放实验室公开裸板 PCB 缺陷检测数据集。
- 引用论文：*Huang, W., & Wei, P. (2019). A PCB Dataset for Defects Detection and Classification. arXiv:1901.08204*。
- 收录样本：Board 01 无缺陷模板图（`01_template.jpg`）及 6 类典型缺陷图（`missing_hole`、`mouse_bite`、`open_circuit`、`short`、`spur`、`spurious_copper`），已等比例缩放至 `2000 × 1046` 以便轻量分发与本地演示。

## 2. ONNX 缺陷检测模型（`assets/models/pcb_yolo26s_int8.onnx`）
- 来源：Hugging Face 开源模型 `kshitij1507/PCB-AOI-Hardware-Constraint`（`best_int8.onnx`），基于 PKU-Market-PCB 6 类缺陷训练并量化为 INT8 端到端 ONNX 模型（输入 `[1, 3, 640, 640]`，输出 `[1, 300, 6]`）。
- 许可协议：**MIT License**。
