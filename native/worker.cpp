#include "core.hpp"
#include <iomanip>
#include <algorithm>
#include <chrono>
#include <cmath>
#include <fstream>
#include <iostream>
#include <random>
#include <set>
#include <sstream>
#include <string_view>
using namespace ds;
// 步长无法整除时将最后一块贴到右边或底边，确保原图边缘被覆盖。
static std::vector<int> positions(int size, int tile, int step)
{
    std::vector<int> r;
    int end = std::max(0, size - tile);
    for (int64_t i = 0; i < end; i += step)
        r.push_back(static_cast<int>(i));
    r.push_back(end);
    return r;
}
static std::wstring suffix(fs::path p)
{
    auto s = p.extension().wstring();
    std::transform(s.begin(), s.end(), s.begin(), ::towlower);
    return s;
}
struct SourceOrigin
{
    std::string sha256, original;
    bool augmented = false;
};

static bool legacyDerivedName(const fs::path &source)
{
    auto name = source.stem().wstring();
    std::transform(name.begin(), name.end(), name.begin(), ::towlower);
    std::wstring_view stem = name;
    if (stem.size() >= 6 && stem.substr(stem.size() - 6) == L"_empty")
        stem.remove_suffix(6);
    auto last = stem.rfind(L'_');
    if (last == std::wstring_view::npos)
        return false;
    auto digitsAfter = [](std::wstring_view piece, std::wstring_view prefix) {
        return piece.size() > prefix.size() && piece.substr(0, prefix.size()) == prefix &&
               std::all_of(piece.begin() + prefix.size(), piece.end(), [](wchar_t c) { return c >= L'0' && c <= L'9'; });
    };
    auto tail = stem.substr(last);
    if (digitsAfter(tail, L"_aug"))
        return true;
    auto head = stem.substr(0, last);
    auto penultimate = head.rfind(L'_');
    return penultimate != std::wstring_view::npos && digitsAfter(head.substr(penultimate), L"_x") && digitsAfter(tail, L"_y");
}

static SourceOrigin readOrigin(const fs::path &source)
{
    auto sidecar = source;
    sidecar += L".origin.tsv";
    auto contents = readBoundedText(sidecar, 256 * 1024, "Image origin record is oversized");
    if (!contents)
    {
        // 旧版派生图仍可用于处理，但没有证据时保留未知标志，阻止其被当作独立原图分组。
        return {legacyDerivedName(source) ? "unknown" : "",
                utf8(fs::absolute(source).lexically_normal().wstring())};
    }
    std::istringstream text(std::move(*contents));
    std::string row, field;
    std::getline(text, row);
    if (!row.empty() && row.back() == '\r')
        row.pop_back();
    std::istringstream fields(row);
    std::vector<std::string> values;
    while (std::getline(fields, field, '\t'))
        values.push_back(field);
    if (values.size() != 5 || values[0] != "dataenhance-origin-v1" || values[2].empty() || values[3].empty() ||
        (values[1] != "unknown" && (values[1].size() != 64 ||
         values[1].find_first_not_of("0123456789abcdef") != std::string::npos)) ||
        (values[4] != "tile" && values[4] != "augment" && values[4] != "augment-copy" && values[4] != "original") ||
        std::getline(text, field))
        throw std::runtime_error("Invalid image origin record");
    return {values[1], values[2], values[4] == "augment" || values[4] == "augment-copy"};
}

static std::string originRecord(const fs::path &source, const SourceOrigin &origin, const char *operation)
{
    // 保留根图摘要和路径，同时记录本次操作的直接输入，供后续划分合并全部后代。
    return "dataenhance-origin-v1\t" + origin.sha256 + "\t" + origin.original + "\t" +
           utf8(fs::absolute(source).lexically_normal().wstring()) + "\t" + operation + "\n";
}

static void output(const Args &a, fs::path src, std::wstring stem, const cv::Mat &img, const Labels &l, Task t,
                   bool angle, bool deg, const std::string &origin)
{
    auto ip = fs::path(get(a, L"outImages")) / (stem + suffix(src));
    auto lp = fs::path(get(a, L"outLabels")) / (stem + L".txt");
    savePair(ip, lp, img, labelText(l, img.size(), t, angle, deg), origin);
}
// 每张源图只解码并解析一次。正常裁切使用引用原缓冲区的 ROI，小图需要分配补边缓冲区。
static int tile(const Args &a, fs::path src, const cv::Mat &img, const Labels &labels, Task t, bool deg, int &produced,
                const std::string &origin)
{
    int w = integer(a, L"width", 640, 1, 8192), h = integer(a, L"height", 640, 1, 8192),
        sx = get(a, L"overlapX").empty() ? integer(a, L"strideX", std::min(600, w), 1, w)
                                         : w - integer(a, L"overlapX", 0, 0, w - 1),
        sy = get(a, L"overlapY").empty() ? integer(a, L"strideY", std::min(600, h), 1, h)
                                         : h - integer(a, L"overlapY", 0, 0, h - 1);
    double min = number(a, L"minArea", 100, 0, 1e9);
    bool keep = flag(a, L"keepEmpty", true), angle = flag(a, L"angleOutput"), partial = flag(a, L"keepPartial", true);
    auto axisCount = [](int size, int tile, int step) -> int64_t {
        int64_t end = std::max(0, size - tile);
        return (end + step - 1) / step + 1;
    };
    if (axisCount(img.cols, w, sx) * axisCount(img.rows, h, sy) > 1000000)
        throw std::runtime_error("Too many tiles: increase stride");
    auto xs = positions(img.cols, w, sx), ys = positions(img.rows, h, sy);
    int &count = produced;
    count = 0;
    try
    {
        for (int y : ys)
            for (int x : xs)
            {
                checkCancel(a);
                int cw = std::min(w, img.cols - x), ch = std::min(h, img.rows - y);
                auto l = clipped(labels, t, {float(x), float(y), float(cw), float(ch)}, min, partial);
                if (l.empty() && !keep)
                    continue;
                cv::Mat roi = img(cv::Rect(x, y, cw, ch)), padded;
                if (cw != w || ch != h)
                {
                    cv::copyMakeBorder(roi, padded, 0, h - ch, 0, w - cw, cv::BORDER_CONSTANT);
                    roi = padded;
                }
                auto s = src.stem().wstring() + L"_x" + std::to_wstring(x) + L"_y" + std::to_wstring(y) +
                         (l.empty() ? L"_empty" : L"");
                output(a, src, s, roi, l, t, angle, deg, origin);
                count++;
            }
    }
    catch (...)
    {
        if (get(a, L"manifest").empty())
            line("PARTIAL " + std::to_string(count));
        throw;
    }
    return count;
}
// 像素与标注顶点使用同一仿射或透视矩阵，变换后的轮廓仍对齐目标。
static void warp(const cv::Mat &source, cv::Mat &image, Labels &labels, const cv::Mat &m, bool perspective, cv::Mat &dst)
{
    if (perspective)
        cv::warpPerspective(source, dst, m, source.size(), cv::INTER_LINEAR, cv::BORDER_CONSTANT);
    else
        cv::warpAffine(source, dst, m, source.size(), cv::INTER_LINEAR, cv::BORDER_CONSTANT);
    for (auto &l : labels)
    {
        Poly p;
        if (perspective)
            cv::perspectiveTransform(l.points, p, m);
        else
            cv::transform(l.points, p, m);
        l.points = std::move(p);
    }
    std::swap(image, dst);
    labels = clipped(labels, Task::Seg, {0, 0, float(image.cols), float(image.rows)}, 0);
}
// 逐张生成增强样本，降低增强倍数增加时的峰值内存。
static int augment(const Args &a, fs::path src, const cv::Mat &original, const Labels &labels, Task t, bool deg,
                   int &produced, const std::string &origin)
{
    const int n = integer(a, L"count", 5, 1, 100), w = original.cols, h = original.rows;
    double min = number(a, L"minArea", 10, 0, 1e9);
    const std::vector<std::wstring> ops = {L"rotate",     L"perspective", L"shift", L"flip",
                                           L"brightness", L"contrast",    L"noise", L"cutout"};
    const double defaults[] = {.3, .3, .3, .3, .5, .3, .3, .1};
    std::vector<int> enabled;
    std::vector<double> rates(8);
    for (int k = 0; k < 8; k++)
    {
        rates[k] = number(a, ops[k] + L"Rate", defaults[k], 0, 1);
        if (flag(a, ops[k], k == 0 || k == 1 || k == 3 || k == 4) && rates[k] > 0)
            enabled.push_back(k);
    }
    if (enabled.empty())
        throw std::runtime_error("Enable at least one transformation with nonzero probability");
    double maxRot = number(a, L"maxAngle", 20, 0, 360), off = number(a, L"offset", .1, 0, .5),
           shift = number(a, L"shiftRatio", .15, 0, .5), bmin = number(a, L"brightnessMin", .8, .1, 3),
           bmax = number(a, L"brightnessMax", 1.2, bmin, 3), cmin = number(a, L"contrastMin", .7, .1, 3),
           cmax = number(a, L"contrastMax", 1.3, cmin, 3), sigma = number(a, L"sigma", 10, 0, 100),
           iou = number(a, L"iou", .2, 0, 1);
    int hole = integer(a, L"holeSize", 20, 1, 500), holes = integer(a, L"holes", 1, 1, 20);
    auto seed = integer(a, L"seed", 42, 0, 2147483647);
    std::mt19937 rng((unsigned)seed ^ (unsigned long)std::hash<std::wstring>{}(src.filename().wstring()));
    auto u = [&](double x, double y) { return std::uniform_real_distribution<double>(x, y)(rng); };
    int &count = produced;
    count = 0;
    const bool keepEmpty = flag(a, L"keepEmpty", true), angleOutput = flag(a, L"angleOutput");
    const std::wstring stem = src.stem().wstring();
    cv::Mat image, scratch, noise;
    Labels l;
    std::vector<int> selected;
    selected.reserve(ops.size());
    try
    {
        for (int i = 1; i <= n; i++)
        {
            checkCancel(a);
            // 第一个变换读原图并写入工作缓冲区。只有原地遮挡需要先复制原图。
            bool hasBuffer = false;
            l = labels;
            selected.clear();
            for (int k : enabled)
                if (u(0, 1) < rates[k])
                    selected.push_back(k);
            if (selected.empty())
                selected.push_back(enabled[std::uniform_int_distribution<size_t>(0, enabled.size() - 1)(rng)]);
            for (int k : selected)
            {
                const auto &source = hasBuffer ? image : original;
                switch (k)
                {
                case 0: {
                    auto m = cv::getRotationMatrix2D({w / 2.f, h / 2.f}, u(-maxRot, maxRot), 1);
                    warp(source, image, l, m, false, scratch);
                    break;
                }
                case 1: {
                    auto from = corners(0, 0, float(w), float(h)), to = from;
                    for (auto &p : to)
                    {
                        p.x += float(u(-off, off) * w);
                        p.y += float(u(-off, off) * h);
                    }
                    if (!cv::isContourConvex(to) || std::abs(cv::contourArea(to)) <= 1.0)
                        continue;
                    warp(source, image, l, cv::getPerspectiveTransform(from, to), true, scratch);
                    break;
                }
                case 2: {
                    cv::Mat m = (cv::Mat_<double>(2, 3) << 1, 0, u(-shift, shift) * w, 0, 1, u(-shift, shift) * h);
                    warp(source, image, l, m, false, scratch);
                    break;
                }
                case 3: {
                    int code = std::uniform_int_distribution<int>(-1, 1)(rng);
                    cv::flip(source, image, code);
                    for (auto &q : l)
                        for (auto &p : q.points)
                        {
                            if (code != 0)
                                p.x = w - p.x;
                            if (code <= 0)
                                p.y = h - p.y;
                        }
                    break;
                }
                case 4:
                    source.convertTo(image, -1, u(bmin, bmax), 0);
                    break;
                case 5: {
                    double f = u(cmin, cmax);
                    source.convertTo(image, -1, f, 128 * (1 - f));
                    break;
                }
                case 6: {
                    noise.create(source.size(), CV_16SC3);
                    cv::RNG crng(rng());
                    crng.fill(noise, cv::RNG::NORMAL, 0, sigma);
                    cv::add(source, noise, image, cv::noArray(), CV_8U);
                    break;
                }
                case 7: {
                    if (!hasBuffer)
                        original.copyTo(image);
                    int hw = std::min(hole, w), hh = std::min(hole, h);
                    int placed = 0;
                    for (int tries = 0; tries < holes * 64 && placed < holes; tries++)
                    {
                        cv::Rect r(std::uniform_int_distribution<int>(0, w - hw)(rng),
                                   std::uniform_int_distribution<int>(0, h - hh)(rng), hw, hh);
                        bool ok = true;
                        for (auto &o : l)
                        {
                            auto b = cv::boundingRect(o.points);
                            double inter = (b & r).area(), uni = (double)b.area() + r.area() - inter;
                            if (inter > 0 &&
                                (inter / std::max(1., uni) > iou || inter / std::max(1., (double)b.area()) > iou))
                            {
                                ok = false;
                                break;
                            }
                        }
                        if (ok)
                        {
                            image(r).setTo(cv::Scalar::all(0));
                            placed++;
                        }
                    }
                    if (placed < holes)
                        line("WARN cutout placement limited");
                    break;
                }
                }
                hasBuffer = true;
            }
            l = clipped(l, t, {0, 0, float(w), float(h)}, min);
            if (l.empty() && !keepEmpty)
                continue;
            auto s = stem + L"_aug" + std::to_wstring(i) + (l.empty() ? L"_empty" : L"");
            output(a, src, s, hasBuffer ? image : original, l, t, angleOutput, deg, origin);
            count++;
        }
    }
    catch (...)
    {
        if (get(a, L"manifest").empty())
            line("PARTIAL " + std::to_string(count));
        throw;
    }
    return count;
}
// 绘制前只缩放预览图，从原图像素坐标换算叠加轮廓。
static int preview(const Args &a, const cv::Mat &image, const Labels &labels)
{
    double scale = std::min(1., 1600. / std::max(image.cols, image.rows));
    cv::Mat img;
    if (scale < 1)
        cv::resize(image, img, {}, scale, scale, cv::INTER_AREA);
    else
        img = image.clone();
    for (auto &l : labels)
    {
        std::vector<cv::Point> pts;
        for (auto p : l.points)
            pts.emplace_back(cvRound(p.x * scale), cvRound(p.y * scale));
        auto color = cv::Scalar(70.0 + double(l.id * 31LL % 185), 220.0 - double(l.id * 43LL % 150),
                                80.0 + double(l.id * 73LL % 175));
        cv::polylines(img, pts, true, color, 2, cv::LINE_AA);
        auto p = pts[0];
        p.x = std::clamp(p.x, 0, img.cols - 1);
        p.y = std::clamp(p.y, 16, std::max(16, img.rows - 1));
        cv::putText(img, std::to_string(l.id), p, cv::FONT_HERSHEY_SIMPLEX, .65, color, 2, cv::LINE_AA);
    }
    writeImage(get(a, L"preview"), img);
    line("OBJECTS " + std::to_string(labels.size()));
    std::set<int> ids;
    for (const auto &label : labels)
        ids.insert(label.id);
    for (int id : ids)
        line("CLASS_ID " + std::to_string(id));
    return 1;
}

// 两档颜色容差都能围出紧凑、闭合的点所在区域时，才用原始像素细化小目标边缘。
static cv::Mat detailComponent(const Args &a, cv::Size size, cv::Point seed)
{
    fs::path path = get(a, L"detailRgb");
    if (path.empty())
        return {};
    if (size.width > 256 || size.height > 256)
        throw std::runtime_error("Invalid detail image size");
    cv::Mat rgb(size, CV_8UC3);
    auto bytes = rgb.total() * rgb.elemSize();
    if (fs::file_size(path) != bytes ||
        !std::ifstream(path, std::ios::binary).read(reinterpret_cast<char *>(rgb.data), static_cast<std::streamsize>(bytes)))
        throw std::runtime_error("Invalid detail RGB data");
    cv::Vec3b base = rgb.at<cv::Vec3b>(seed);
    auto select = [&](int tolerance) {
        cv::Mat mask;
        cv::Scalar lower(base[0] - tolerance, base[1] - tolerance, base[2] - tolerance);
        cv::Scalar upper(base[0] + tolerance, base[1] + tolerance, base[2] + tolerance);
        cv::inRange(rgb, lower, upper, mask);
        cv::floodFill(mask, seed, 127, nullptr, 0, 0, 4);
        cv::compare(mask, 127, mask, cv::CMP_EQ);
        return mask;
    };
    auto tight = select(12), loose = select(28);
    int tightArea = cv::countNonZero(tight), looseArea = cv::countNonZero(loose);
    auto bounds = cv::boundingRect(loose);
    bool closed = bounds.x > 0 && bounds.y > 0 && bounds.br().x < size.width && bounds.br().y < size.height;
    if (!closed || tightArea < 6 || tightArea < .80 * looseArea || looseArea > size.area() * .25)
        return {};
    return loose;
}

// 在原图像素网格计算欧氏距离。外扩的工作区按原图边界裁剪，可以越过提示裁剪窗口。
static cv::Mat offsetMask(const cv::Mat &component, cv::Point &origin, cv::Size image, cv::Point seed, int offset)
{
    const auto bounds = cv::boundingRect(component);
    if (bounds.empty())
        return {};
    const auto global = origin + bounds.tl();
    const bool expand = offset > 0;
    const int left = expand ? std::min(offset, global.x) : 1;
    const int top = expand ? std::min(offset, global.y) : 1;
    const int right = expand ? std::min(offset, image.width - global.x - bounds.width) : 1;
    const int bottom = expand ? std::min(offset, image.height - global.y - bounds.height) : 1;
    cv::Mat work, distance, adjusted;
    cv::copyMakeBorder(component(bounds), work, top, bottom, left, right,
                       cv::BORDER_CONSTANT | cv::BORDER_ISOLATED, cv::Scalar(0));
    if (expand)
        cv::bitwise_not(work, work);
    cv::distanceTransform(work, distance, cv::DIST_L2, cv::DIST_MASK_PRECISE);
    cv::compare(distance, std::abs(offset), adjusted, expand ? cv::CMP_LE : cv::CMP_GT);
    origin = global - cv::Point(left, top);
    if (expand)
        return adjusted;

    // 内缩可能切断窄连接。优先保留原点所在部分，原点消失时保留面积最大的部分。
    cv::Mat labels, stats, centroids;
    int count = cv::connectedComponentsWithStats(adjusted, labels, stats, centroids, 8);
    if (count <= 1)
        return {};
    const auto point = seed - bounds.tl() + cv::Point(left, top);
    int selected = cv::Rect({}, adjusted.size()).contains(point) ? labels.at<int>(point) : 0;
    if (selected == 0)
    {
        selected = 1;
        for (int i = 2; i < count; ++i)
            if (stats.at<int>(i, cv::CC_STAT_AREA) > stats.at<int>(selected, cv::CC_STAT_AREA))
                selected = i;
    }
    cv::compare(labels, selected, adjusted, cv::CMP_EQ);
    return adjusted;
}

// 二次核对最终保留的连通域。局部坐标来自原图，缩放规则与模型提示点一致。
static bool componentMatchesPrompts(const Args &a, const cv::Mat &component, int width, int height)
{
    const auto points = get(a, L"promptPoints");
    if (points.empty())
        return true;
    std::wistringstream stream(points);
    stream.imbue(std::locale::classic());
    double x, y;
    int type, count = 0;
    bool matches = true;
    while (stream >> x)
    {
        if (!(stream >> y >> type) || !std::isfinite(x) || !std::isfinite(y) ||
            x < 0 || x >= width || y < 0 || y >= height || (type != 0 && type != 1) || ++count > 128)
            throw std::runtime_error("Invalid mask prompt points");
        const int col = std::min(component.cols - 1, int(x * component.cols / width));
        const int row = std::min(component.rows - 1, int(y * component.rows / height));
        matches = matches && ((component.at<unsigned char>(row, col) != 0) == (type == 1));
    }
    if (!stream.eof())
        throw std::runtime_error("Invalid mask prompt points");
    return matches;
}

// 从提示点所在的连通域生成局部图像像素坐标。调用端将局部坐标平移回原图。
static int maskShape(const Args &a, Task t)
{
    int width = integer(a, L"width", 1, 1, INT_MAX);
    int height = integer(a, L"height", 1, 1, INT_MAX);
    int offset = integer(a, L"contourOffset", 0, -INT_MAX, INT_MAX);
    bool sourcePixels = !get(a, L"detailRgb").empty();
    cv::Point seed;
    if (sourcePixels || offset != 0)
        seed = {integer(a, L"sourceSeedX", 0, 0, width - 1), integer(a, L"sourceSeedY", 0, 0, height - 1)};
    cv::Mat component;
    if (sourcePixels)
    {
        component = detailComponent(a, {width, height}, seed);
        if (component.empty())
            return 0;
    }
    else
    {
        constexpr int inputSize = 1024;
        int maskWidth = integer(a, L"maskWidth", 256, 1, inputSize);
        int maskHeight = integer(a, L"maskHeight", 256, 1, inputSize);
        int scaledWidth = integer(a, L"scaledWidth", 1, 1, inputSize);
        int scaledHeight = integer(a, L"scaledHeight", 1, 1, inputSize);
        int x = std::min(scaledWidth - 1, int(number(a, L"seedX", 0, 0, scaledWidth)));
        int y = std::min(scaledHeight - 1, int(number(a, L"seedY", 0, 0, scaledHeight)));
        fs::path path = get(a, L"mask");
        cv::Mat logits(maskHeight, maskWidth, CV_32FC1);
        auto bytes = logits.total() * logits.elemSize();
        if (fs::file_size(path) != bytes ||
            !std::ifstream(path, std::ios::binary).read(reinterpret_cast<char *>(logits.data),
                                                      static_cast<std::streamsize>(bytes)) ||
            !cv::checkRange(logits))
            throw std::runtime_error("Invalid float32 mask");

        cv::Mat upsampled;
        cv::resize(logits, upsampled, {inputSize, inputSize}, 0, 0, cv::INTER_LINEAR);
        cv::compare(upsampled(cv::Rect(0, 0, scaledWidth, scaledHeight)), 0, component, cv::CMP_GT);
        if (!component.at<unsigned char>(y, x))
            return 0;
        cv::floodFill(component, {x, y}, 127, nullptr, 0, 0, 8);
        cv::compare(component, 127, component, cv::CMP_EQ);
        if (flag(a, L"smallTarget") && cv::countNonZero(component) > component.total() * .55)
            return 0;
    }

    if (!componentMatchesPrompts(a, component, width, height))
        return 0;

    cv::Point regionOrigin, outlineOrigin;
    cv::Size image(width, height), outlineSize(width, height);
    if (offset != 0)
    {
        image = {integer(a, L"imageWidth", width, width, INT_MAX),
                 integer(a, L"imageHeight", height, height, INT_MAX)};
        regionOrigin = {integer(a, L"regionX", 0, 0, image.width - width),
                        integer(a, L"regionY", 0, 0, image.height - height)};
        outlineOrigin = regionOrigin;
        if (!sourcePixels)
            cv::resize(component, component, {width, height}, 0, 0, cv::INTER_NEAREST_EXACT);
        component = offsetMask(component, outlineOrigin, image, seed, offset);
        if (component.empty())
        {
            if (offset < 0)
                line("OFFSET_EMPTY");
            return 0;
        }
        outlineSize = component.size();
    }
    // 在较小的原图像素掩码上用 4× 网格跟踪边界，减少窄线轮廓的半像素收缩。
    if ((sourcePixels || offset != 0) && t != Task::Det && component.total() <= 512 * 512)
        cv::resize(component, component, {4 * component.cols, 4 * component.rows}, 0, 0, cv::INTER_NEAREST);

    float sx = float(outlineSize.width) / component.cols, sy = float(outlineSize.height) / component.rows;
    Poly shape;
    if (t == Task::Det)
    {
        auto r = cv::boundingRect(component);
        shape = corners(r.x * sx, r.y * sy, (r.x + r.width) * sx, (r.y + r.height) * sy);
    }
    else
    {
        std::vector<std::vector<cv::Point>> contours;
        cv::findContours(component, contours, cv::RETR_EXTERNAL, cv::CHAIN_APPROX_SIMPLE);
        if (contours.empty())
            return 0;
        const auto &outline = contours.front();
        for (const auto &p : outline)
            shape.emplace_back((p.x + .5f) * sx, (p.y + .5f) * sy);
        if (t == Task::Seg)
        {
            // 用原图像素控制近似误差，避免缩放比例变化放大细小轮廓的损失。
            Poly simplified;
            cv::approxPolyDP(shape, simplified, std::clamp(cv::arcLength(shape, true) * .001, .25, 1.25), true);
            if (simplified.size() >= 3)
                shape = std::move(simplified);
        }
        if (shape.size() < 3)
            return 0;
    }
    for (auto &p : shape)
        p += cv::Point2f(outlineOrigin);
    if (t == Task::Obb)
    {
        auto fitted = clipped({{0, shape}}, t, {0, 0, float(image.width), float(image.height)}, 0);
        if (fitted.empty())
            return 0;
        shape = std::move(fitted.front().points);
    }
    for (auto &p : shape)
        p -= cv::Point2f(regionOrigin);
    std::ostringstream row;
    row.imbue(std::locale::classic());
    row << "SHAPE" << std::setprecision(9);
    for (auto p : shape)
        row << ' ' << p.x << ' ' << p.y;
    line(row.str());
    return 1;
}

// 单图 CLI 和批次清单共用此入口。每张图的解码缓冲区在处理下一行前释放。
static int processFile(const Args &a, int &produced)
{
    auto op = get(a, L"op");
    auto t = task(a);
    if (op == L"maskShape")
        return maskShape(a, t);
    bool deg = flag(a, L"degrees");
    fs::path src = get(a, L"image");
    bool derived = op == L"tile" || op == L"augment";
    auto origin = derived ? readOrigin(src) : SourceOrigin{};
    // 带 _empty 后缀的裁切负样本按规则跳过。选择保留时，按原名和原字节复制一对图像及标签。
    if (op == L"augment")
    {
        auto stem = src.stem().wstring();
        std::transform(stem.begin(), stem.end(), stem.begin(), ::towlower);
        if (stem.size() >= 6 && stem.compare(stem.size() - 6, 6, L"_empty") == 0)
        {
            if (!flag(a, L"keepEmpty", true))
                return 0;
            fs::path label = get(a, L"label");
            bool missing = flag(a, L"missingEmpty");
            readLabels(label, readImageSize(src), t, deg, missing);
            auto text = fs::exists(label) ? readText(label) : std::string{};
            if (origin.sha256.empty())
                origin.sha256 = imageSha256(src);
            checkCancel(a);
            copyImagePair(src, fs::path(get(a, L"outImages")) / src.filename(),
                          fs::path(get(a, L"outLabels")) / (src.stem().wstring() + L".txt"), text,
                          originRecord(src, origin, "augment-copy"));
            produced = 1;
            line("INFO retained original _empty image: " + utf8(src.filename().wstring()));
            return produced;
        }
    }
    auto img = readImage(src, derived && origin.sha256.empty() ? &origin.sha256 : nullptr);
    auto labels = readLabels(get(a, L"label"), img.size(), t, deg, flag(a, L"missingEmpty"));
    if (op == L"tile")
        return tile(a, src, img, labels, t, deg, produced, originRecord(src, origin, origin.augmented ? "augment" : "tile"));
    if (op == L"augment")
        return augment(a, src, img, labels, t, deg, produced, originRecord(src, origin, "augment"));
    if (op == L"preview")
        return preview(a, img, labels);
    throw std::runtime_error("Unknown operation");
}

static std::string singleLine(std::string s)
{
    std::replace(s.begin(), s.end(), '\r', ' ');
    std::replace(s.begin(), s.end(), '\n', ' ');
    std::replace(s.begin(), s.end(), '\t', ' ');
    return s;
}

// 清单以制表符分隔 ID、图像路径、标签路径、图像输出目录和标签输出目录。
// 有界分块复用进程，异常按图像隔离。开始写输出前先发送 FILE_BEGIN，供父进程定位中断位置。
static int processBatch(const Args &base)
{
    auto op = get(base, L"op");
    if (op != L"tile" && op != L"augment")
        throw std::runtime_error("Manifest only supports tile/augment");
    std::ifstream f(fs::path(get(base, L"manifest")), std::ios::binary);
    if (!f)
        throw std::runtime_error("Cannot open batch manifest");
    Args a = base;
    std::string row;
    while (std::getline(f, row))
    {
        checkCancel(base);
        if (!row.empty() && row.back() == '\r')
            row.pop_back();
        std::vector<std::string> fields;
        std::istringstream ss(row);
        std::string item;
        while (std::getline(ss, item, '\t'))
            fields.push_back(item);
        if (fields.size() != 5 || fields[0].empty() || fields[0].find_first_not_of("0123456789") != std::string::npos)
            throw std::runtime_error("Invalid batch manifest record");
        const std::string id = fields[0];
        a[L"image"] = wide(fields[1]);
        a[L"label"] = wide(fields[2]);
        a[L"outImages"] = wide(fields[3]);
        a[L"outLabels"] = wide(fields[4]);
        line("FILE_BEGIN " + id);
        int produced = 0;
        try
        {
            processFile(a, produced);
            line("FILE_RESULT " + id + " OK " + std::to_string(produced));
        }
        catch (const std::exception &e)
        {
            bool cancelled = std::string(e.what()) == "CANCELLED";
            line("FILE_RESULT " + id + (cancelled ? " CANCEL " : " ERROR ") + std::to_string(produced) + " " +
                 singleLine(e.what()));
            if (cancelled)
                return 1;
        }
        catch (...)
        {
            line("FILE_RESULT " + id + " ERROR " + std::to_string(produced) + " Unknown native exception");
        }
    }
    if (!f.eof())
        throw std::runtime_error("Batch manifest read failed");
    line("BATCH_DONE");
    return 0;
}

int wmain(int argc, wchar_t **argv)
{
    try
    {
        auto a = args(argc, argv);
        waitForNativeDebugger(a);
        configureOpenCv();
        if (!get(a, L"manifest").empty())
            return processBatch(a);
        checkCancel(a);
        int produced = 0;
        int count = processFile(a, produced);
        line("OK " + std::to_string(count));
        return 0;
    }
    catch (const std::exception &e)
    {
        line(std::string("ERROR ") + e.what());
        return 1;
    }
    catch (...)
    {
        line("ERROR unknown native exception");
        return 2;
    }
}
