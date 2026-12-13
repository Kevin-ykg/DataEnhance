#include "core.hpp"
#include <algorithm>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <cwctype>
#include <fstream>
#include <functional>
#include <iomanip>
#include <iostream>
#include <memory>
#include <optional>
#include <opencv2/core/utils/logger.hpp>
#include <set>
#include <sstream>
#include <system_error>
#include <wincodec.h>
#include <windows.h>
#include <bcrypt.h>
#include <wrl/client.h>
#include <array>
#pragma comment(lib, "windowscodecs.lib")
#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "bcrypt.lib")
namespace ds
{
std::string utf8(const std::wstring &s)
{
    if (s.empty())
        return {};
    int n = WideCharToMultiByte(CP_UTF8, WC_ERR_INVALID_CHARS, s.data(), (int)s.size(), nullptr, 0, nullptr, nullptr);
    if (!n)
        throw std::runtime_error("Invalid Unicode");
    std::string r(n, ' ');
    WideCharToMultiByte(CP_UTF8, 0, s.data(), (int)s.size(), r.data(), n, nullptr, nullptr);
    return r;
}
std::wstring wide(const std::string &s)
{
    if (s.empty())
        return {};
    int n = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, s.data(), (int)s.size(), nullptr, 0);
    if (!n)
        throw std::runtime_error("Invalid UTF-8");
    std::wstring r(n, L' ');
    MultiByteToWideChar(CP_UTF8, 0, s.data(), (int)s.size(), r.data(), n);
    return r;
}
void line(const std::string &msg)
{
    std::cout << msg << std::endl;
}
std::string readText(const fs::path &p)
{
    std::ifstream f(p, std::ios::binary);
    if (!f)
        throw std::runtime_error("Cannot read: " + utf8(p.wstring()));
    return {std::istreambuf_iterator<char>(f), {}};
}

static std::wstring nativePath(const fs::path &path)
{
    auto name = path.is_absolute() ? path.native() : fs::absolute(path).native();
    if (name.size() < MAX_PATH || name.rfind(L"\\\\?\\", 0) == 0)
        return name;
    name = fs::path(name).lexically_normal().native();
    if (name.rfind(L"\\\\", 0) == 0)
        return L"\\\\?\\UNC\\" + name.substr(2);
    return L"\\\\?\\" + name;
}

// 从同一个句柄读取长度和内容，合并此前独立的存在性、大小和内容查询。
class InputFile
{
    HANDLE _handle;

public:
    explicit InputFile(const fs::path &path)
        : _handle(CreateFileW(nativePath(path).c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE,
                              nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr))
    {
        if (_handle != INVALID_HANDLE_VALUE)
            return;
        const auto error = GetLastError();
        if (error != ERROR_FILE_NOT_FOUND && error != ERROR_PATH_NOT_FOUND)
            throw std::system_error(static_cast<int>(error), std::system_category(), "Cannot read: " + utf8(path.wstring()));
    }
    InputFile(const InputFile &) = delete;
    InputFile &operator=(const InputFile &) = delete;
    ~InputFile()
    {
        if (*this)
            CloseHandle(_handle);
    }

    explicit operator bool() const noexcept { return _handle != INVALID_HANDLE_VALUE; }

    uint64_t size() const
    {
        LARGE_INTEGER length{};
        if (!GetFileSizeEx(_handle, &length))
            throw std::runtime_error("Cannot read input size");
        return static_cast<uint64_t>(length.QuadPart);
    }

    void read(void *data, DWORD length) const
    {
        auto *bytes = static_cast<unsigned char *>(data);
        while (length > 0)
        {
            DWORD read = 0;
            if (!ReadFile(_handle, bytes, length, &read, nullptr) || read == 0)
                throw std::runtime_error("Input read failed");
            bytes += read;
            length -= read;
        }
    }
};

std::optional<std::string> readBoundedText(const fs::path &p, size_t maxBytes, const char *oversized)
{
    InputFile input(p);
    if (!input)
        return std::nullopt;
    const auto size = input.size();
    if (size > maxBytes || size > MAXDWORD)
        throw std::runtime_error(oversized);
    std::string text(static_cast<size_t>(size), '\0');
    input.read(text.data(), static_cast<DWORD>(size));
    return text;
}

void writeText(const fs::path &p, const std::string &s)
{
    std::ofstream f(p, std::ios::binary | std::ios::trunc);
    if (!f || !(f.write(s.data(), s.size())))
        throw std::runtime_error("Cannot write: " + utf8(p.wstring()));
    f.close();
    if (!f)
        throw std::runtime_error("Write failed");
}
Args args(int argc, wchar_t **argv)
{
    Args a;
    for (int i = 1; i < argc; i += 2)
    {
        if (i + 1 >= argc)
            throw std::runtime_error("Expected key value pairs");
        if (!a.emplace(argv[i], argv[i + 1]).second)
            throw std::runtime_error("Duplicate parameter: " + utf8(argv[i]));
    }
    return a;
}
std::wstring get(const Args &a, const std::wstring &k, const std::wstring &def)
{
    auto i = a.find(k);
    return i == a.end() ? def : i->second;
}
double number(const Args &a, const std::wstring &k, double def, double lo, double hi)
{
    auto s = get(a, k);
    if (s.empty())
    {
        if (!std::isfinite(def) || def < lo || def > hi)
            throw std::runtime_error("Invalid default/range for parameter: " + utf8(k));
        return def;
    }
    size_t n = 0;
    double v = std::stod(s, &n);
    if (n != s.size() || !std::isfinite(v) || v < lo || v > hi)
        throw std::runtime_error("Invalid parameter: " + utf8(k));
    return v;
}
int integer(const Args &a, const std::wstring &k, int def, int lo, int hi)
{
    double v = number(a, k, def, lo, hi);
    if (std::floor(v) != v)
        throw std::runtime_error("Integer required: " + utf8(k));
    return (int)v;
}
void checkCancel(const Args &a)
{
    auto p = get(a, L"cancel");
    if (!p.empty() && fs::exists(p))
        throw std::runtime_error("CANCELLED");
}
void waitForNativeDebugger(const Args &a)
{
#ifdef _DEBUG
    wchar_t enabled[8]{};
    if (!GetEnvironmentVariableW(L"DATAENHANCE_WAIT_FOR_NATIVE_DEBUGGER", enabled, 8) || std::wstring(enabled) != L"1")
        return;

    // worker 可能在附加调试器前结束。Debug 模式提供按需等待，WPF 日志会显示 PID。
    line("DEBUG waiting for native debugger; PID " + std::to_string(GetCurrentProcessId()));
    const ULONGLONG deadline = GetTickCount64() + 120000;
    while (!IsDebuggerPresent() && GetTickCount64() < deadline)
    {
        checkCancel(a);
        Sleep(100);
    }
    if (IsDebuggerPresent())
        DebugBreak();
    else
        line("WARN debugger attach wait timed out; continuing");
#else
    (void)a;
#endif
}

bool flag(const Args &a, const std::wstring &k, bool def)
{
    auto s = get(a, k);
    if (s.empty())
        return def;
    if (s != L"0" && s != L"1")
        throw std::runtime_error("Boolean parameter must be 0 or 1: " + utf8(k));
    return s == L"1";
}
Task task(const Args &a)
{
    auto s = get(a, L"task", L"Det");
    if (s == L"Det")
        return Task::Det;
    if (s == L"Seg")
        return Task::Seg;
    if (s == L"Obb")
        return Task::Obb;
    throw std::runtime_error("Invalid task");
}
void configureOpenCv()
{
    // 外层已限制并行 worker 数。禁用可选 OpenCV 并行插件，避免嵌套线程池和无用的 DLL 探测。
    _putenv_s("OPENCV_PARALLEL_PRIORITY_ONETBB", "0");
    _putenv_s("OPENCV_PARALLEL_PRIORITY_TBB", "0");
    _putenv_s("OPENCV_PARALLEL_PRIORITY_OPENMP", "0");
    cv::utils::logging::setLogLevel(cv::utils::logging::LOG_LEVEL_WARNING);
    cv::setNumThreads(1);
}
// 以原始文件字节标识原图。正常解码直接复用压缩缓冲区，复制负样本时按块读取。
class Sha256
{
    BCRYPT_HASH_HANDLE hash = nullptr;
public:
    Sha256()
    {
        if (BCryptCreateHash(BCRYPT_SHA256_ALG_HANDLE, &hash, nullptr, 0, nullptr, 0, 0) < 0)
            throw std::runtime_error("Cannot initialize SHA-256");
    }
    Sha256(const Sha256 &) = delete;
    Sha256 &operator=(const Sha256 &) = delete;
    ~Sha256() { BCryptDestroyHash(hash); }
    void update(unsigned char *data, size_t length)
    {
        if (BCryptHashData(hash, data, static_cast<ULONG>(length), 0) < 0)
            throw std::runtime_error("Cannot hash image bytes");
    }
    std::string finish()
    {
        std::array<unsigned char, 32> bytes{};
        if (BCryptFinishHash(hash, bytes.data(), static_cast<ULONG>(bytes.size()), 0) < 0)
            throw std::runtime_error("Cannot finalize image checksum");
        constexpr char hex[] = "0123456789abcdef";
        std::string result;
        result.reserve(64);
        for (auto byte : bytes)
        {
            result += hex[byte >> 4];
            result += hex[byte & 15];
        }
        return result;
    }
};

std::string imageSha256(const fs::path &p)
{
    std::ifstream stream(p, std::ios::binary);
    if (!stream)
        throw std::runtime_error("Cannot read image for SHA-256");
    std::array<unsigned char, 64 * 1024> bytes{};
    Sha256 sha;
    while (stream.read(reinterpret_cast<char *>(bytes.data()), bytes.size()) || stream.gcount() > 0)
        sha.update(bytes.data(), static_cast<size_t>(stream.gcount()));
    if (!stream.eof() || stream.bad())
        throw std::runtime_error("Image read failed");
    return sha.finish();
}

// Windows 下用文件系统路径读入字节，然后交给 OpenCV 解码，兼容中文路径。
cv::Mat readImage(const fs::path &p, std::string *sourceSha256)
{
    InputFile input(p);
    if (!input)
        throw std::runtime_error("Image read failed: " + utf8(p.wstring()));
    auto size = input.size();
    if (size == 0 || size > 1024ull * 1024 * 1024)
        throw std::runtime_error("Invalid/oversized image file");
    std::vector<unsigned char> bytes(static_cast<size_t>(size));
    input.read(bytes.data(), static_cast<DWORD>(size));
    // 保持原始像素排列，让原生裁切窗口与 WPF 标注坐标使用同一图像方向。
    auto img = cv::imdecode(bytes, cv::IMREAD_COLOR | cv::IMREAD_IGNORE_ORIENTATION);
    if (img.empty())
        throw std::runtime_error("Invalid image");
    if (sourceSha256)
    {
        Sha256 sha;
        sha.update(bytes.data(), bytes.size());
        *sourceSha256 = sha.finish();
    }
    return img;
}

// 通过 WIC 读取尺寸可省去 RGB 解码。COM 与工厂复用，各图像帧按作用域释放。
cv::Size readImageSize(const fs::path &p)
{
    using Microsoft::WRL::ComPtr;
    struct Reader
    {
        bool uninit = false;
        ComPtr<IWICImagingFactory> factory;
        Reader()
        {
            HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
            uninit = SUCCEEDED(hr);
            if (uninit || hr == RPC_E_CHANGED_MODE)
                CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&factory));
        }
        ~Reader()
        {
            factory.Reset();
            if (uninit)
                CoUninitialize();
        }
    };
    thread_local Reader reader;
    auto bytes = fs::file_size(p);
    if (bytes == 0 || bytes > 1024ull * 1024 * 1024)
        throw std::runtime_error("Invalid/oversized image file");
    if (reader.factory)
    {
        ComPtr<IWICBitmapDecoder> decoder;
        ComPtr<IWICBitmapFrameDecode> frame;
        UINT w = 0, h = 0;
        if (SUCCEEDED(reader.factory->CreateDecoderFromFilename(p.c_str(), nullptr, GENERIC_READ,
                                                                WICDecodeMetadataCacheOnDemand, &decoder)) &&
            SUCCEEDED(decoder->GetFrame(0, &frame)) && SUCCEEDED(frame->GetSize(&w, &h)) && w > 0 && h > 0 &&
            w <= INT_MAX && h <= INT_MAX)
            return {static_cast<int>(w), static_cast<int>(h)};
    }
    // 不支持或损坏的图像头回退到完整解码，由同一路径报告图像错误。
    return readImage(p).size();
}

bool isJpeg(const fs::path &p)
{
    std::ifstream f(p, std::ios::binary);
    unsigned char magic[2]{};
    return bool(f.read(reinterpret_cast<char *>(magic), 2)) && magic[0] == 0xff && magic[1] == 0xd8;
}
static std::vector<uchar> encodeImage(const fs::path &p, const cv::Mat &image)
{
    std::vector<uchar> b;
    auto ext = p.extension().string();
    if (!cv::imencode(ext, image, b,
                      ext == ".jpg" || ext == ".jpeg" ? std::vector<int>{cv::IMWRITE_JPEG_QUALITY, 95}
                                                      : std::vector<int>{}))
        throw std::runtime_error("Image encode failed");
    return b;
}
void writeImage(const fs::path &p, const cv::Mat &image)
{
    auto b = encodeImage(p, image);
    std::ofstream f(p, std::ios::binary | std::ios::trunc);
    if (!f.write((char *)b.data(), b.size()))
        throw std::runtime_error("Image write failed");
    f.close();
    if (!f)
        throw std::runtime_error("Image flush failed");
}
Poly corners(float x1, float y1, float x2, float y2)
{
    return {{x1, y1}, {x2, y1}, {x2, y2}, {x1, y2}};
}
Poly rectPoints(const cv::RotatedRect &r)
{
    Poly p(4);
    r.points(p.data());
    return p;
}
static cv::Rect2f bounds(const Poly &p)
{
    float x = p[0].x, y = p[0].y, X = x, Y = y;
    for (auto q : p)
    {
        x = std::min(x, q.x);
        y = std::min(y, q.y);
        X = std::max(X, q.x);
        Y = std::max(Y, q.y);
    }
    return {x, y, X - x, Y - y};
}
static double area(const Poly &p)
{
    return p.size() < 3 ? 0 : std::abs(cv::contourArea(p));
}
// Match the editor's simple-polygon test, including collinear overlaps.
static bool simplePolygon(const Poly &p)
{
    constexpr double eps = 1e-6;
    const auto on = [](cv::Point2d a, cv::Point2d b, cv::Point2d q) {
        return q.x >= std::min(a.x,b.x)-eps && q.x <= std::max(a.x,b.x)+eps &&
               q.y >= std::min(a.y,b.y)-eps && q.y <= std::max(a.y,b.y)+eps;
    };
    for (size_t i = 0; i < p.size(); ++i)
    {
        const cv::Point2d a = p[i], b = p[(i+1)%p.size()];
        if (cv::norm(b-a) < eps) return false;
        for (size_t j = i+2; j < p.size(); ++j)
        {
            if ((j+1)%p.size() == i) continue;
            const cv::Point2d c = p[j], d = p[(j+1)%p.size()];
            const double x = (b-a).cross(c-a), y = (b-a).cross(d-a);
            const double u = (d-c).cross(a-c), v = (d-c).cross(b-c);
            if ((x*y < 0 && u*v < 0) ||
                (std::abs(x)<=eps && on(a,b,c)) || (std::abs(y)<=eps && on(a,b,d)) ||
                (std::abs(u)<=eps && on(c,d,a)) || (std::abs(v)<=eps && on(c,d,b)))
                return false;
        }
    }
    return true;
}

Labels readLabels(const fs::path &p, cv::Size sz, Task t, bool degrees, bool missing)
{
    auto text = readBoundedText(p, 64 * 1024 * 1024, "Label too large");
    if (!text)
    {
        if (missing)
        {
            line("WARN missing label (treated as empty): " + utf8(p.filename().wstring()));
            return {};
        }
        throw std::runtime_error("Missing label: " + utf8(p.filename().wstring()));
    }
    if (text->rfind("\xef\xbb\xbf", 0) == 0)
        text->erase(0, 3);
    std::istringstream in(std::move(*text));
    in.imbue(std::locale::classic());
    std::string row;
    Labels out;
    int n = 0;
    while (std::getline(in, row))
    {
        ++n;
        std::istringstream s(row);
        s.imbue(std::locale::classic());
        s >> std::ws;
        if (s.eof())
            continue;
        double id;
        std::vector<double> v;
        double z;
        auto fail = [&]() { throw std::runtime_error("Invalid annotation at line " + std::to_string(n)); };
        if (!(s >> id) || !std::isfinite(id) || id < 0 || id > 2147483647 || id != std::floor(id))
            fail();
        while (s >> z)
        {
            if (!std::isfinite(z) || std::abs(z) > 100000)
                fail();
            v.push_back(z);
        }
        if (!s.eof())
            fail();
        Poly pts;
        float w = (float)sz.width, h = (float)sz.height;
        if (t == Task::Det && v.size() == 4)
        {
            if (v[2] <= 0 || v[3] <= 0)
                fail();
            pts = corners(float((v[0] - v[2] / 2) * w), float((v[1] - v[3] / 2) * h), float((v[0] + v[2] / 2) * w),
                          float((v[1] + v[3] / 2) * h));
        }
        else if (t == Task::Obb && v.size() == 5)
        {
            if (v[2] <= 0 || v[3] <= 0)
                fail();
            pts = rectPoints(cv::RotatedRect({float(v[0] * w), float(v[1] * h)}, {float(v[2] * w), float(v[3] * h)},
                                             float(v[4] * (degrees ? 1 : 180 / CV_PI))));
        }
        else if ((t == Task::Obb && v.size() == 8) || (t == Task::Seg && v.size() >= 6 && v.size() % 2 == 0))
        {
            for (size_t i = 0; i < v.size(); i += 2)
                pts.emplace_back(float(v[i] * w), float(v[i + 1] * h));
        }
        else
            fail();
        if (t == Task::Obb)
        {
            Poly hull;
            cv::convexHull(pts, hull);
            if (hull.size() != 4)
                fail();
            pts = std::move(hull);
        }
        if (t == Task::Seg && pts.size() > 3 && pts.front() == pts.back())
            pts.pop_back();
        if (area(pts) <= 1e-6 || (t == Task::Seg && !simplePolygon(pts)))
            fail();
        out.push_back({(int)id, std::move(pts)});
    }
    return out;
}
// 依次对裁切框的四条边执行 Sutherland–Hodgman 求交，将交点落在确定的边界坐标。
static Poly clipPoly(Poly p, cv::Rect2f r)
{
    for (int edge = 0; edge < 4; edge++)
    {
        Poly next;
        if (p.empty())
            break;
        auto val = [&](cv::Point2f q) {
            switch (edge)
            {
            case 0:
                return q.x - r.x;
            case 1:
                return r.x + r.width - q.x;
            case 2:
                return q.y - r.y;
            default:
                return r.y + r.height - q.y;
            }
        };
        auto a = p.back();
        float da = val(a);
        for (auto b : p)
        {
            float db = val(b);
            if ((da >= 0) != (db >= 0))
            {
                float f = da / (da - db);
                auto point = a + (b - a) * f;
                // 精确贴边使相反方向的边可稳定配对，避免大图中的浮点误差留下多余边。
                switch (edge)
                {
                case 0:
                    point.x = r.x;
                    break;
                case 1:
                    point.x = r.x + r.width;
                    break;
                case 2:
                    point.y = r.y;
                    break;
                default:
                    point.y = r.y + r.height;
                    break;
                }
                next.push_back(point);
            }
            if (db >= 0)
                next.push_back(b);
            a = b;
            da = db;
        }
        p = std::move(next);
    }
    return p;
}
// 裁切后的多个不连通部分可能被贴边的往返路径连接。先在边界顶点拆边，
// 再抵消方向相反的边，最后提取各独立闭合轮廓。
static std::vector<Poly> splitClippedWalk(const Poly &p, cv::Rect2f r)
{
    if (p.size() < 3)
        return {};
    if (cv::isContourConvex(p))
        return {p};
    constexpr double precision = 10000.;
    using Key = std::pair<long long, long long>;
    auto key = [&](cv::Point2f q) -> Key { return {std::llround(q.x * precision), std::llround(q.y * precision)}; };
    auto k0 = key(r.tl()), k1 = key(r.br());
    std::map<Key, int> index;
    Poly points;
    std::vector<int> walk;
    auto node = [&](cv::Point2f q) {
        Key k = key(q);
        auto [it, inserted] = index.emplace(k, (int)points.size());
        if (inserted)
            points.push_back(q);
        return it->second;
    };
    for (auto q : p)
    {
        int i = node(q);
        if (walk.empty() || walk.back() != i)
            walk.push_back(i);
    }
    if (walk.size() > 1 && walk.front() == walk.back())
        walk.pop_back();
    if (walk.size() < 3)
        return {};
    std::vector<std::pair<long long, int>> borders[4];
    for (size_t i = 0; i < points.size(); i++)
    {
        auto k = key(points[i]);
        if (k.first == k0.first)
            borders[0].push_back({k.second, (int)i});
        if (k.first == k1.first)
            borders[1].push_back({k.second, (int)i});
        if (k.second == k0.second)
            borders[2].push_back({k.first, (int)i});
        if (k.second == k1.second)
            borders[3].push_back({k.first, (int)i});
    }
    for (auto &b : borders)
        std::sort(b.begin(), b.end());
    std::map<std::pair<int, int>, int> edges;
    auto add = [&](int a, int b) {
        if (a == b)
            return;
        auto reverse = edges.find({b, a});
        if (reverse != edges.end() && reverse->second)
        {
            if (--reverse->second == 0)
                edges.erase(reverse);
        }
        else
            edges[{a, b}]++;
    };
    for (size_t i = 0; i < walk.size(); i++)
    {
        int a = walk[i], b = walk[(i + 1) % walk.size()];
        auto A = key(points[a]), B = key(points[b]);
        int side = -1;
        if (A.first == B.first && A.first == k0.first)
            side = 0;
        else if (A.first == B.first && A.first == k1.first)
            side = 1;
        else if (A.second == B.second && A.second == k0.second)
            side = 2;
        else if (A.second == B.second && A.second == k1.second)
            side = 3;
        if (side < 0)
        {
            add(a, b);
            continue;
        }
        auto ca = side < 2 ? A.second : A.first, cb = side < 2 ? B.second : B.first;
        auto &list = borders[side];
        auto from = std::upper_bound(list.begin(), list.end(), std::make_pair(std::min(ca, cb), INT_MAX));
        auto to = std::lower_bound(list.begin(), list.end(), std::make_pair(std::max(ca, cb), INT_MIN));
        std::vector<int> middle;
        for (auto it = from; it != to; ++it)
            middle.push_back(it->second);
        if (ca > cb)
            std::reverse(middle.begin(), middle.end());
        int prev = a;
        for (int v : middle)
        {
            add(prev, v);
            prev = v;
        }
        add(prev, b);
    }
    std::vector<std::vector<int>> outgoing(points.size());
    for (auto &e : edges)
        for (int n = 0; n < e.second; n++)
            outgoing[e.first.first].push_back(e.first.second);
    std::vector<Poly> result;
    std::vector<int> position(points.size(), -1);
    for (size_t i = 0; i < outgoing.size(); i++)
    {
        while (!outgoing[i].empty())
        {
            std::vector<int> path{(int)i};
            position[i] = 0;
            while (!path.empty())
            {
                int current = path.back();
                if (outgoing[current].empty())
                {
                    if (path.size() != 1)
                        throw std::runtime_error("Cannot resolve clipped polygon topology");
                    position[current] = -1;
                    break;
                }
                int next = outgoing[current].back();
                outgoing[current].pop_back();
                if (position[next] >= 0)
                {
                    int begin = position[next];
                    Poly cycle;
                    for (size_t j = (size_t)begin; j < path.size(); j++)
                    {
                        cycle.push_back(points[path[j]]);
                        if (j > (size_t)begin)
                            position[path[j]] = -1;
                    }
                    path.resize((size_t)begin + 1);
                    if (area(cycle) > 1e-5)
                        result.push_back(std::move(cycle));
                }
                else
                {
                    position[next] = (int)path.size();
                    path.push_back(next);
                }
            }
        }
    }
    double sum = 0;
    for (auto &q : result)
        sum += area(q);
    if (std::abs(sum - area(p)) > std::max(1e-3, area(p) * 1e-5))
        throw std::runtime_error("Clipped polygon topology/area mismatch");
    return result;
}
Labels clipped(const Labels &labels, Task t, cv::Rect2f r, double minArea, bool partial)
{
    Labels out;
    const auto areaThreshold = std::max(1e-5, minArea);
    for (auto &l : labels)
    {
        auto b = bounds(l.points);
        if ((b & r).area() <= 0)
            continue;
        bool inside = b.x >= r.x && b.y >= r.y && b.br().x <= r.br().x && b.br().y <= r.br().y;
        if (!partial && !inside)
            continue;
        auto p = inside ? l.points : clipPoly(l.points, r);
        if (area(p) < 1e-5)
            continue;
        auto addComponent = [&](Poly &component)
        {
            if (area(component) < areaThreshold)
                return;
            for (auto &q : component)
            {
                q.x -= r.x;
                q.y -= r.y;
            }
            if (t == Task::Det)
            {
                auto a = bounds(component);
                component = corners(a.x, a.y, a.br().x, a.br().y);
            }
            if (t == Task::Obb)
            {
                auto rr = cv::minAreaRect(component);
                rr.center.x = std::clamp(rr.center.x, 0.f, r.width);
                rr.center.y = std::clamp(rr.center.y, 0.f, r.height);
                component = rectPoints(rr);
                // 等比缩小可保持四边正交，避免逐顶点截断破坏旋转矩形。
                float factor = 1;
                for (auto q : component)
                {
                    auto d = q - rr.center;
                    if (d.x > 0)
                        factor = std::min(factor, (r.width - rr.center.x) / d.x);
                    if (d.x < 0)
                        factor = std::min(factor, -rr.center.x / d.x);
                    if (d.y > 0)
                        factor = std::min(factor, (r.height - rr.center.y) / d.y);
                    if (d.y < 0)
                        factor = std::min(factor, -rr.center.y / d.y);
                }
                rr.size.width *= std::max(0.f, factor);
                rr.size.height *= std::max(0.f, factor);
                component = rectPoints(rr);
            }
            if (area(component) >= areaThreshold)
                out.push_back({l.id, std::move(component)});
        };
        // 只有跨越裁切边界的 Seg 轮廓可能分成多个部分。
        if (t == Task::Seg && !inside)
            for (auto &component : splitClippedWalk(p, r))
                addComponent(component);
        else
            addComponent(p);
    }
    return out;
}
// 归一化分母是补边后的实际输出尺寸。
std::string labelText(const Labels &labels, cv::Size sz, Task t, bool angleFormat, bool degrees)
{
    std::ostringstream s;
    s.imbue(std::locale::classic());
    s << std::fixed << std::setprecision(8);
    for (auto &l : labels)
    {
        if (l.points.size() < 3)
            continue;
        s << l.id;
        auto write = [&](double x, double y) {
            s << " " << std::clamp(x / sz.width, 0., 1.) << " " << std::clamp(y / sz.height, 0., 1.);
        };
        if (t == Task::Det)
        {
            auto b = bounds(l.points);
            write(b.x + b.width / 2, b.y + b.height / 2);
            write(b.width, b.height);
        }
        else if (t == Task::Obb && angleFormat)
        {
            auto r = cv::minAreaRect(l.points);
            write(r.center.x, r.center.y);
            write(r.size.width, r.size.height);
            s << " " << r.angle * (degrees ? 1. : CV_PI / 180.);
        }
        else
            for (auto q : l.points)
                write(q.x, q.y);
        s << "\n";
    }
    return s.str();
}
fs::path uniqueTemporaryPath(const fs::path &destination)
{
    GUID id{};
    wchar_t token[40]{};
    if (FAILED(CoCreateGuid(&id)) || !StringFromGUID2(id, token, 40))
        throw std::runtime_error("Cannot generate temporary file name");
    return destination.parent_path() /
           (destination.stem().wstring() + L".partial-" + token + destination.extension().wstring());
}
static void commitPair(const fs::path &image, const fs::path &label, const std::string &text,
                       const std::string &origin, const std::function<void(const fs::path &)> &write)
{
    auto provenance = image;
    provenance += L".origin.tsv";
    if (fs::exists(image) || fs::exists(label) || (!origin.empty() && fs::exists(provenance)))
        throw std::runtime_error("Output already exists: " + utf8(image.filename().wstring()));
    auto ti = uniqueTemporaryPath(image), tl = uniqueTemporaryPath(label);
    fs::path to;
    bool movedLabel = false, movedOrigin = false;
    try
    {
        write(ti);
        writeText(tl, text);
        if (!origin.empty())
        {
            to = uniqueTemporaryPath(provenance);
            writeText(to, origin);
            fs::rename(to, provenance);
            movedOrigin = true;
        }
        fs::rename(tl, label);
        movedLabel = true;
        // 图像最后发布。即使进程被强制结束，也不会出现已发布的图像缺少本次来源记录。
        fs::rename(ti, image);
    }
    catch (...)
    {
        std::error_code ec;
        fs::remove(ti, ec);
        fs::remove(tl, ec);
        if (!to.empty())
            fs::remove(to, ec);
        if (movedLabel)
            fs::remove(label, ec);
        if (movedOrigin)
            fs::remove(provenance, ec);
        throw;
    }
}

// 保持暂存文件的句柄打开，以无覆盖方式重命名和按句柄回滚，省去关闭后重新打开。
class OutputFile
{
    HANDLE _handle;
    bool _committed = false;

    static void fail(const char *message)
    {
        const auto error = GetLastError();
        throw std::system_error(static_cast<int>(error), std::system_category(), message);
    }

public:
    explicit OutputFile(const fs::path &path)
        : _handle(CreateFileW(nativePath(path).c_str(), GENERIC_WRITE | DELETE, FILE_SHARE_READ, nullptr,
                              CREATE_NEW, FILE_ATTRIBUTE_NORMAL, nullptr))
    {
        if (_handle == INVALID_HANDLE_VALUE)
            fail("Cannot create output");
    }
    OutputFile(const OutputFile &) = delete;
    OutputFile &operator=(const OutputFile &) = delete;
    ~OutputFile()
    {
        if (!_committed)
        {
            FILE_DISPOSITION_INFO remove{TRUE};
            SetFileInformationByHandle(_handle, FileDispositionInfo, &remove, sizeof(remove));
        }
        CloseHandle(_handle);
    }

    void write(const void *data, size_t length)
    {
        const auto *bytes = static_cast<const unsigned char *>(data);
        while (length > 0)
        {
            const auto count = static_cast<DWORD>(std::min<size_t>(length, MAXDWORD));
            DWORD written = 0;
            if (!WriteFile(_handle, bytes, count, &written, nullptr))
                fail("Cannot write output");
            if (written == 0)
                throw std::runtime_error("Output write made no progress");
            bytes += written;
            length -= written;
        }
    }

    void renameTo(const fs::path &path)
    {
        const auto name = nativePath(path);
        const auto nameBytes = name.size() * sizeof(wchar_t);
        const auto size = static_cast<DWORD>(sizeof(FILE_RENAME_INFO) + nameBytes);
        auto memory = std::make_unique<unsigned char[]>(size);
        auto *info = new (memory.get()) FILE_RENAME_INFO{};
        info->FileNameLength = static_cast<DWORD>(nameBytes);
        std::memcpy(info->FileName, name.data(), nameBytes);
        if (!SetFileInformationByHandle(_handle, FileRenameInfo, info, size))
            fail("Cannot publish output");
    }

    void commit() noexcept { _committed = true; }
};

void savePair(const fs::path &image, const fs::path &label, const cv::Mat &img, const std::string &text,
              const std::string &origin)
{
    auto encoded = encodeImage(image, img);
    OutputFile outputImage(uniqueTemporaryPath(image));
    outputImage.write(encoded.data(), encoded.size());
    // 保持标签句柄独占写入，只有整个样本提交后才让后续工作读取它。
    OutputFile outputLabel(label);
    outputLabel.write(text.data(), text.size());
    std::optional<OutputFile> outputOrigin;
    if (!origin.empty())
    {
        auto provenance = image;
        provenance += L".origin.tsv";
        // 来源文件独占创建。图像发布前没有读者会把该来源识别成一张完成的样本。
        outputOrigin.emplace(provenance);
        outputOrigin->write(origin.data(), origin.size());
    }
    outputImage.renameTo(image);
    outputLabel.commit();
    outputImage.commit();
    if (outputOrigin)
        outputOrigin->commit();
}

// 直接保留 JPEG 压缩字节可省去重复编码并保持原画质。
void copyImagePair(const fs::path &source, const fs::path &image, const fs::path &label, const std::string &text,
                   const std::string &origin)
{
    commitPair(image, label, text, origin, [&](const fs::path &tmp) {
        if (!fs::copy_file(source, tmp, fs::copy_options::overwrite_existing))
            throw std::runtime_error("Image copy failed");
    });
}
std::vector<fs::path> images(const fs::path &dir)
{
    std::vector<fs::path> out;
    for (auto &e : fs::directory_iterator(dir))
    {
        if (!e.is_regular_file())
            continue;
        auto x = e.path().extension().wstring();
        std::transform(x.begin(), x.end(), x.begin(), ::towlower);
        if (x == L".jpg" || x == L".jpeg" || x == L".png" || x == L".bmp" || x == L".tif" || x == L".tiff")
            out.push_back(e.path());
    }
    std::sort(out.begin(), out.end());
    return out;
}
} // namespace ds
