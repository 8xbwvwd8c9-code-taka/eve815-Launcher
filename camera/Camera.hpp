#pragma once

namespace camera {
struct Track {
    bool horizontal;
    bool vertical;
};

// EVE815 projects a four-frame axial step to 48 px horizontally or 24 px
// vertically. Other animations and direction tables keep the viewport bounds.
inline Track track(int heading, int frames, int x, int y) {
    return {
        frames == 4 && (heading == 3 || heading == 7) && (x == 12 || x == -12) && y == 0,
        frames == 4 && (heading == 1 || heading == 5) && x == 0 && (y == 6 || y == -6)
    };
}

inline int clampPixel(int value, int low, int end) {
    return value < low ? low : value >= end ? end - 1 : value;
}

inline int horizontalPixel(int center, int dx, int left, int right, Track axis) {
    if (axis.horizontal && center == 80 && left == 68 && right == 93 && dx >= -24 && dx <= 24)
        return center + dx;
    return clampPixel(center + dx, left, right);
}

inline int verticalPixel(int center, int dy, int top, int bottom, Track axis) {
    if (axis.vertical && center == 60 && top == 54 && bottom == 67 && dy >= -12 && dy <= 12)
        return center + dy;
    return clampPixel(center + dy, top, bottom);
}

// Switch the whole tile once at the midpoint, then return the offset to zero.
inline int offset(int halfStep, int elapsed, int duration) {
    const int mid = duration / 2;
    if (elapsed < mid)
        return static_cast<int>(static_cast<long long>(halfStep) * elapsed / mid);
    return static_cast<int>(-static_cast<long long>(halfStep) * (duration - elapsed) / (duration - mid));
}

inline int estimate(int previous, unsigned int interval) {
    return interval >= 120 && interval <= 650 ? (previous * 3 + static_cast<int>(interval)) / 4 : previous;
}
} // namespace camera
