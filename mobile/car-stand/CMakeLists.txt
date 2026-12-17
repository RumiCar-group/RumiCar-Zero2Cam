# The car on a desk without its hardware: the real rumicar-core (main.cpp, the
# control loop, the servers, the driving logics) linked with stand-ins for the
# three places where it touches the board: the GPIO lines, the I2C ToF sensors
# and the camera.  The drive PWM is the real code writing sysfs-style files.
# Used to check the mobile application against the car's own code over TCP.
cmake_minimum_required(VERSION 3.25)
project(RumiCarStand LANGUAGES CXX)
set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)
if(NOT CMAKE_BUILD_TYPE)
  set(CMAKE_BUILD_TYPE Release CACHE STRING "Build type" FORCE)
endif()

get_filename_component(CAR ${CMAKE_CURRENT_SOURCE_DIR}/../../car ABSOLUTE)
set(CORE ${CAR}/core/src)
file(STRINGS ${CAR}/CMakeLists.txt VERSION_LINE REGEX "^set\\(RUMICAR_VERSION ")
string(REGEX MATCH "[0-9]+\\.[0-9]+\\.[0-9]+" CAR_VERSION "${VERSION_LINE}")

find_package(nlohmann_json 3.11 REQUIRED)
find_package(OpenSSL REQUIRED COMPONENTS Crypto)
find_package(Threads REQUIRED)
find_package(PkgConfig REQUIRED)
pkg_check_modules(TURBOJPEG REQUIRED IMPORTED_TARGET libturbojpeg)

add_executable(rumicar-core-stand
  ${CORE}/main.cpp ${CORE}/config.cpp ${CORE}/manifest.cpp ${CORE}/sha256.cpp ${CORE}/logic_loader.cpp
  ${CORE}/version_store.cpp ${CORE}/car_state.cpp ${CORE}/request_handler.cpp ${CORE}/wifi.cpp ${CORE}/power.cpp
  ${CORE}/upload.cpp ${CORE}/util/process.cpp ${CORE}/util/atomic_file.cpp ${CORE}/drive_settings.cpp
  ${CORE}/net/socket.cpp ${CORE}/net/telemetry_frame.cpp ${CORE}/net/telemetry_server.cpp ${CORE}/net/control_server.cpp
  ${CORE}/run_identity.cpp
  ${CORE}/hw/pwm.cpp ${CORE}/hw/soft_pwm.cpp ${CORE}/hw/drv8835.cpp ${CORE}/hw/motor_stop.cpp
  ${CORE}/camera/jpeg.cpp ${CORE}/camera/camera_control.cpp
  stand_board.cpp stand_camera.cpp)
target_include_directories(rumicar-core-stand PRIVATE ${CORE} ${CAR}/include)
target_compile_definitions(rumicar-core-stand PRIVATE RUMICAR_CORE_VERSION="${CAR_VERSION}+stand")
target_link_libraries(rumicar-core-stand PRIVATE nlohmann_json::nlohmann_json OpenSSL::Crypto PkgConfig::TURBOJPEG
                      Threads::Threads ${CMAKE_DL_LIBS})
target_link_options(rumicar-core-stand PRIVATE -rdynamic)
if(APPLE)
  # The stand also runs on a Mac, for the iPhone simulator: the few Linux calls of the network code.
  target_compile_options(rumicar-core-stand PRIVATE -include ${CMAKE_CURRENT_SOURCE_DIR}/mac_compat.hpp)
endif()
