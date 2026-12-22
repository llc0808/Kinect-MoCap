// 骨架拟合核心，Mac 与 Windows 共用。只依赖标准 C++，不碰任何系统接口。
//
// 每个人用一副“骨长和粗细固定”的骨架去解释三种证据：二维关键点的视线、深度相机测到的身体表面、上一帧的运动。
// 骨长和粗细不是写死的，而是边看边估计，证据越多越确定。
//
// 坐标：Kinect 相机空间，米，x 向画面右、y 向上、z 远离传感器。关节次序同 Kinect SDK 2.0 的 JointType。
#pragma once
#include <stdint.h>
#ifdef __cplusplus
extern "C" {
#endif

enum { SF_JOINTS = 25, SF_LENGTHS = 12, SF_GIRTHS = 6 };

typedef struct {
  float origin[3], dir[3];  // 这个二维关键点对应的视线（dir 为单位向量），真实关节应该在线上
  float sigma;              // 横向误差（米）；<= 0 表示没检测到
  float z;                  // 由表面深度推出的关节深度初值（米）；0 = 不知道
} SFRay;

typedef struct {
  const uint16_t *depth;    // 512x424，毫米，0 = 无效
  const float *ray;         // 每像素两个数：X/Z、Y/Z（图像向下为正），已去畸变
  const uint8_t *index;     // 512x424 人体编号图
  int body;                 // 要拟合的编号
  float floor[4];           // 地面方程（法线 + 高度）；全 0 = 不知道
  float face;               // 朝向线索：1 = 看得见正脸，-1 = 只看得见后脑，0 = 不知道，9 = 证据的左右不会认反，别去猜
  float lag;                // 彩色画面比深度画面晚多少秒（可为负）；两台相机不同步，动作快时要补偿
} SFScene;

typedef struct {
  float position[SF_JOINTS][3];
  float velocity[SF_JOINTS][3];  // 米/秒
  float sigma[SF_JOINTS];   // 估计误差（米）
  uint8_t state[SF_JOINTS]; // 0 没有，1 推断，2 看到
  float length[SF_LENGTHS]; // 下脊柱 上脊柱 颈 头 半肩宽 上臂 前臂 手 半胯宽 大腿 小腿 脚
  float girth[SF_GIRTHS];   // 头 躯干 手臂 手 大腿 小腿 的粗细系数
  float surface;            // 拟合后身体表面的中位误差（米）
  int points;               // 参与拟合的表面点
  int flipped;              // 这一帧纠正了左右颠倒
} SFResult;

typedef struct SFBody SFBody;
SFBody *sf_create(void);
void sf_destroy(SFBody *b);
void sf_reset(SFBody *b);
// 拟合一帧。返回 0 表示证据不足，out 无效。
int sf_solve(SFBody *b, const SFScene *scene, const SFRay rays[SF_JOINTS], double time, SFResult *out);

#ifdef __cplusplus
}
#endif
