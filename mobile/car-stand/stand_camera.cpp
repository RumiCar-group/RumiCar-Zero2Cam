// Stand-in for the camera: the synthetic picture of the vision tests
// (car/tests/data/vision/frame.ppm, named by RUMICAR_STAND_IMAGE) with a white
// bar that moves one step per image, at the configured rate and JPEG quality.
#include <atomic>
#include <chrono>
#include <cstdlib>
#include <fstream>
#include <mutex>
#include <stdexcept>
#include <thread>

#include "camera/image_source.hpp"
#include "camera/jpeg.hpp"

namespace rumicar::cam {

namespace {

class StandCamera final : public ImageSource {
public:
    explicit StandCamera(const CameraConfig& cfg) : cfg_(cfg) {
        const char* path = std::getenv("RUMICAR_STAND_IMAGE");
        std::ifstream in(path ? path : "", std::ios::binary);
        std::string magic;
        unsigned max = 0;
        in >> magic >> width_ >> height_ >> max;
        in.get();
        if (!in || magic != "P6" || max != 255) throw std::runtime_error("RUMICAR_STAND_IMAGE must name a binary PPM");
        rgb_.resize(static_cast<size_t>(width_) * height_ * 3);
        in.read(reinterpret_cast<char*>(rgb_.data()), static_cast<std::streamsize>(rgb_.size()));
        if (!in) throw std::runtime_error("RUMICAR_STAND_IMAGE is cut short");
    }
    ~StandCamera() override { stop(); }

    void start() override {
        if (running_.exchange(true)) return;
        worker_ = std::thread([this] { loop(); });
    }
    void stop() override {
        running_ = false;
        if (worker_.joinable()) worker_.join();
    }
    std::shared_ptr<const Image> latest() const override {
        std::lock_guard<std::mutex> lock(m_);
        return latest_;
    }
    void set_jpeg_enabled(bool enabled) override { jpeg_ = enabled; }
    uint64_t captured() const override { return count_.load(); }
    std::string description() const override { return "stand picture"; }

private:
    void loop() {
        JpegEncoder encoder;
        auto next = std::chrono::steady_clock::now();
        while (running_) {
            auto image = std::make_shared<Image>();
            image->width = width_;
            image->height = height_;
            image->stride = width_ * 3;
            image->rgb = rgb_;
            const auto n = static_cast<uint32_t>(++count_);
            const uint32_t bar = (n * 4) % (width_ - 8);
            for (uint32_t y = height_ - 10; y < height_; ++y)
                for (uint32_t x = bar * 3; x < (bar + 8) * 3; ++x) image->rgb[y * image->stride + x] = 255;
            if (jpeg_) image->jpeg = encoder.encode(image->rgb.data(), width_, height_, image->stride, cfg_.jpeg_quality);
            image->sensor_t_us = static_cast<uint64_t>(
                std::chrono::duration_cast<std::chrono::microseconds>(std::chrono::steady_clock::now().time_since_epoch()).count());
            image->sequence = n;
            {
                std::lock_guard<std::mutex> lock(m_);
                latest_ = std::move(image);
            }
            next += std::chrono::milliseconds(1000 / cfg_.fps);
            std::this_thread::sleep_until(next);
        }
    }

    CameraConfig cfg_;
    uint32_t width_ = 0, height_ = 0;
    std::vector<uint8_t> rgb_;
    std::atomic<bool> running_{false}, jpeg_{false};
    std::atomic<uint64_t> count_{0};
    std::thread worker_;
    mutable std::mutex m_;
    std::shared_ptr<const Image> latest_;
};

} // namespace

std::unique_ptr<ImageSource> make_image_source(const CameraConfig& cfg) { return std::make_unique<StandCamera>(cfg); }

} // namespace rumicar::cam
