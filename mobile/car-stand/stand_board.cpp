// Stand-ins for the board: the GPIO lines (accepted and dropped), the I2C bus
// (nothing on it) and the three ToF sensors (distances that change slowly, so
// the driving logic has something to decide).  Only the car stand links this.
#include <chrono>
#include <cmath>
#include <stdexcept>

#include "hw/gpio.hpp"
#include "hw/i2c.hpp"
#include "hw/vl53l0x.hpp"

namespace rumicar::hw {

GpioOutputs::GpioOutputs(const std::string&, const std::vector<unsigned>& offsets, const std::string&) : offsets_(offsets) {}
GpioOutputs::~GpioOutputs() = default;
void GpioOutputs::set(unsigned, bool) {}

I2cBus::I2cBus(int bus) : label_("stand i2c-" + std::to_string(bus)) {}
I2cBus::~I2cBus() = default;

Vl53l0x::Vl53l0x(I2cBus& bus, GpioOutputs& gpio, unsigned xshut, uint8_t address, std::string label)
    : bus_(bus), gpio_(gpio), xshut_(xshut), address_(address), label_(std::move(label)) {}
Vl53l0x::~Vl53l0x() = default;
void Vl53l0x::init() {}

Vl53l0x::Reading Vl53l0x::read(int) {
    const double t = std::chrono::duration<double>(std::chrono::steady_clock::now().time_since_epoch()).count();
    if (label_ == "tof-left") return {Status::Ok, static_cast<int>(400 + 250 * std::sin(t / 2.0))};
    if (label_ == "tof-right") return {Status::NoTarget, -1};
    return {Status::Ok, static_cast<int>(800 + 600 * std::sin(t / 3.0))};
}

} // namespace rumicar::hw
