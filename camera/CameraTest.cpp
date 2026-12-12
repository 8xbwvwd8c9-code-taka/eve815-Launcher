#include "Camera.hpp"
#include <cassert>
#include <cstdio>
#include <cstdlib>
#include <initializer_list>

using namespace camera;

int main() {
    const int x[] = {-6, 0, 6, 12, 6, 0, -6, -12};
    const int y[] = {-3, -6, -3, 0, 3, 6, 3, 0};
    int peakX = 0, peakY = 0;
    for (int duration : {281, 297, 300, 375, 406, 422, 437, 531, 547, 650, 700}) {
        for (int n : {4, 6, 8, 12}) {
            for (int h = 0; h < 8; ++h) {
                const auto axis = track(h, n, x[h], y[h]);
                const bool horizontal = n == 4 && (h == 3 || h == 7);
                const bool vertical = n == 4 && (h == 1 || h == 5);
                assert(axis.horizontal == horizontal && axis.vertical == vertical);
                int path[701] = {};
                for (int t = 0; t <= duration; ++t) {
                    const int dx = offset(2 * x[h], t, duration);
                    const int dy = offset(2 * y[h], t, duration);
                    const int px = horizontalPixel(80, dx, 68, 93, axis) - 80;
                    const int py = verticalPixel(60, dy, 54, 67, axis) - 60;
                    assert(px == (horizontal ? dx : clampPixel(dx, -12, 13)));
                    assert(py == (vertical ? dy : clampPixel(dy, -6, 7)));
                    if (!horizontal && !vertical) continue;
                    const int distance = 4 * (x[h] + y[h]);
                    path[t] = (t >= duration / 2 ? distance : 0) + px + py;
                    if (t) assert((path[t] - path[t - 1]) * distance >= 0);
                    if (t == duration) assert(path[t] == distance);
                    if (t >= 16) {
                        int& peak = horizontal ? peakX : peakY;
                        const int jump = std::abs(path[t] - path[t - 16]);
                        if (jump > peak) peak = jump;
                    }
                }
            }
        }
    }
    assert(peakX == 4 && peakY == 3);
    assert(!track(3, 4, 12, 1).horizontal && !track(1, 4, 0, -5).vertical);
    assert(horizontalPixel(81, 24, 68, 93, track(3, 4, 12, 0)) == 92);
    assert(verticalPixel(60, -12, 55, 67, track(1, 4, 0, -6)) == 55);
    assert(estimate(300, 119) == 300 && estimate(300, 120) == 255);
    assert(estimate(300, 650) == 387 && estimate(300, 651) == 300);
    std::printf("Camera: 16 ms peaks X=%d Y=%d px\n", peakX, peakY);
}
