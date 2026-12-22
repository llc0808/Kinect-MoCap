// 从深度画面认出地面，并把人体编号图里不属于人的像素去掉、把漏掉的手脚补回来。只依赖标准 C++。
//
// 彩色画面算出来的人体遮罩边缘不准，会把旁边的家具、墙、地板带进来。这里用三条深度线索纠正：
// 1 贴着地面的不是人；
// 2 相机不动时，没有人的地方是什么深度可以慢慢学到，和它一样深的像素就不是人；
// 3 身体表面是连续的，和躯干隔着深度断层、又离得远的小块不是人；和旁边另一个人连成一片的归那个人。
// 遮罩还常常整块漏掉，用两条线索补回来：
// 4 上一刻是谁的、深度也没变，这一刻多半还是谁的；
// 5 比背景近、又紧挨着某人骨头的小块（踢到身前的脚、伸出去的手）是他的。
#pragma once
#include <stdint.h>
#ifdef __cplusplus
extern "C" {
#endif
typedef struct SMMask SMMask;
SMMask *sm_create(void);
void sm_destroy(SMMask *m);
void sm_reset(SMMask *m);   // 换了数据来源
void sm_forget(SMMask *m);  // 人重新编号：背景和地面还记得，只忘掉每个像素上一刻是谁的
// 更新地面方程（法线 + 高度，同 Kinect SDK 的 FloorClipPlane）。返回 1 表示地面已知，写进 floor；否则 floor 全 0
int sm_floor(SMMask *m, const uint16_t *depth, const float *ray, const uint8_t *index, float floor[4]);

// 一根骨头：两端在彩色画面里的位置（像素），身体表面最多离它多远（米）
typedef struct { float ax, ay, bx, by, reach; } SMBone;
#define SM_CELLS (128 * 106)
// 每 4x4 个深度像素一格：横竖方向上离这个人的身体范围还有多少米，负 = 在范围里。没有深度的格子记 9
// mapX、mapY、fx、cx、shift：深度像素换到彩色像素的出厂标定
void sm_near(const uint16_t *depth, const float *mapX, const float *mapY, float fx, float cx, float shift, const SMBone *bones, int n, float *out);

// 一个人。expect：他大约在多远（毫米，躯干表面），0 = 不知道；whole：1 = 手脚都认清楚了，离骨头远的可以放心去掉
// vague：1 = 遮罩这一刻没把他和别人分开，更相信上一刻的归属；near：sm_near 的结果，可以为空
typedef struct { int32_t seat; float expect; int32_t whole, vague; const float *near; } SMPerson;
// depth：512x424 毫米；ray：每像素 X/Z、Y/Z；floor：地面方程，全 0 = 不知道；index：人体编号图，就地修改，255 = 没有人
void sm_clean(SMMask *m, const uint16_t *depth, const float *ray, const float floor[4], uint8_t *index, const SMPerson *people, int n);
#ifdef __cplusplus
}
#endif
