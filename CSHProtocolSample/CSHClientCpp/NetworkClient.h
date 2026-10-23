#pragma once

#define NOMINMAX

#include <winsock2.h>
#include <ws2tcpip.h>
#include <atomic>
#include <cstdint>
#include <functional>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#pragma comment(lib, "Ws2_32.lib")

class NetworkClient
{
public:
    using FrameCallback = std::function<void(const std::vector<uint8_t>&)>;
    using LogCallback = std::function<void(const std::string&)>;

    NetworkClient();
    ~NetworkClient();

    bool Start(const std::string& host, uint16_t port);
    void Stop();

    bool IsConnected() const { return _connected; }

    bool SendCommand(const std::string& cmd, const std::vector<std::string>& args = {});
    bool SendRaw(const uint8_t* data, size_t size);

    void SetFrameCallback(FrameCallback callback) { _frameCallback = std::move(callback); }
    void SetLogCallback(LogCallback callback) { _logCallback = std::move(callback); }

private:
    void Run();
    bool Connect();
    void Disconnect();
    void ReceiveLoop();

    bool TryExtractFrame(std::vector<uint8_t>& src, std::vector<uint8_t>& frame);
    bool TryExtractAD(std::vector<uint8_t>& src, size_t firstAt, std::vector<uint8_t>& frame);
    bool TryExtractAR(std::vector<uint8_t>& src, size_t firstAt, std::vector<uint8_t>& frame);
    bool TryExtractAO(std::vector<uint8_t>& src, size_t firstAt, std::vector<uint8_t>& frame);

    static size_t FindByte(const std::vector<uint8_t>& src, uint8_t value, size_t start);
    static size_t FindCRLF(const std::vector<uint8_t>& src, size_t start);
    static bool IsTail(const std::vector<uint8_t>& src, size_t pos);

    void Log(const std::string& message);

private:
    SOCKET _socket = INVALID_SOCKET;
    std::string _host;
    uint16_t _port = 0;

    std::atomic<bool> _running = false;
    std::atomic<bool> _connected = false;

    std::thread _worker;
    std::mutex _sendMutex;

    FrameCallback _frameCallback;
    LogCallback _logCallback;

    static constexpr int AR_HEADER_SIZE = 44;
    static constexpr int AR_NORMAL_COUNT = 9;
    static constexpr int AR_POMM_COUNT = 17;
    static constexpr int AO_DATA_SIZE = 104;
};