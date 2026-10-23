#include "NetworkClient.h"

#include <algorithm>
#include <chrono>
#include <sstream>

NetworkClient::NetworkClient()
{
}

NetworkClient::~NetworkClient()
{
    Stop();
}

bool NetworkClient::Start(const std::string& host, uint16_t port)
{
    if (_running) return true;

    WSADATA wsaData{};

    if (WSAStartup(MAKEWORD(2, 2), &wsaData) != 0)
    {
        Log("[Client] WSAStartup failed");
        return false;
    }

    _host = host;
    _port = port;
    _running = true;
    _worker = std::thread(&NetworkClient::Run, this);

    return true;
}

void NetworkClient::Stop()
{
    if (!_running && !_worker.joinable()) return;

    _running = false;
    Disconnect();

    if (_worker.joinable()) _worker.join();

    WSACleanup();
}

void NetworkClient::Run()
{
    int backoffMs = 500;

    while (_running)
    {
        if (!Connect())
        {
            if (!_running) break;

            std::this_thread::sleep_for(std::chrono::milliseconds(backoffMs));
            backoffMs = (std::min)(backoffMs * 2, 5000);
            continue;
        }

        backoffMs = 500;

        ReceiveLoop();
        Disconnect();

        if (!_running) break;

        std::this_thread::sleep_for(std::chrono::milliseconds(backoffMs));
    }
}

bool NetworkClient::Connect()
{
    Log("[Client] Connecting to " + _host + ":" + std::to_string(_port) + "...");

    addrinfo hints{};
    hints.ai_family = AF_INET;
    hints.ai_socktype = SOCK_STREAM;
    hints.ai_protocol = IPPROTO_TCP;

    addrinfo* result = nullptr;

    if (getaddrinfo(_host.c_str(), std::to_string(_port).c_str(), &hints, &result) != 0)
    {
        Log("[Client] getaddrinfo failed");
        return false;
    }

    SOCKET sock = INVALID_SOCKET;

    for (addrinfo* ptr = result; ptr != nullptr; ptr = ptr->ai_next)
    {
        sock = socket(ptr->ai_family, ptr->ai_socktype, ptr->ai_protocol);
        if (sock == INVALID_SOCKET) continue;

        BOOL noDelay = TRUE;
        setsockopt(sock, IPPROTO_TCP, TCP_NODELAY, reinterpret_cast<const char*>(&noDelay), sizeof(noDelay));

        if (connect(sock, ptr->ai_addr, static_cast<int>(ptr->ai_addrlen)) == 0) break;

        closesocket(sock);
        sock = INVALID_SOCKET;
    }

    freeaddrinfo(result);

    if (sock == INVALID_SOCKET)
    {
        Log("[Client] Connect failed");
        return false;
    }

    {
        std::lock_guard<std::mutex> lock(_sendMutex);
        _socket = sock;
    }

    _connected = true;
    Log("[Client] Connected");

    return true;
}

void NetworkClient::Disconnect()
{
    _connected = false;

    std::lock_guard<std::mutex> lock(_sendMutex);

    if (_socket != INVALID_SOCKET)
    {
        shutdown(_socket, SD_BOTH);
        closesocket(_socket);
        _socket = INVALID_SOCKET;
    }
}

bool NetworkClient::SendCommand(const std::string& cmd, const std::vector<std::string>& args)
{
    std::ostringstream ss;

    ss << cmd;
    for (const auto& arg : args) ss << "@" << arg;
    ss << "@\r\n";

    std::string packet = ss.str();

    return SendRaw(reinterpret_cast<const uint8_t*>(packet.data()), packet.size());
}

bool NetworkClient::SendRaw(const uint8_t* data, size_t size)
{
    if (!_connected || data == nullptr || size == 0) return false;

    std::lock_guard<std::mutex> lock(_sendMutex);

    if (_socket == INVALID_SOCKET) return false;

    size_t sentTotal = 0;

    while (sentTotal < size)
    {
        int sent = send(_socket, reinterpret_cast<const char*>(data + sentTotal), static_cast<int>(size - sentTotal), 0);

        if (sent == SOCKET_ERROR || sent == 0)
        {
            Log("[TX] Send error");
            return false;
        }

        sentTotal += sent;
    }

    return true;
}

void NetworkClient::ReceiveLoop()
{
    std::vector<uint8_t> ring;
    ring.reserve(64 * 1024);

    uint8_t buffer[8192];

    while (_running && _connected)
    {
        int read = recv(_socket, reinterpret_cast<char*>(buffer), sizeof(buffer), 0);
        if (read <= 0) break;

        ring.insert(ring.end(), buffer, buffer + read);

        int guard = 0;

        while (true)
        {
            std::vector<uint8_t> frame;

            if (!TryExtractFrame(ring, frame)) break;

            if (!frame.empty() && _frameCallback) _frameCallback(frame);

            if (++guard > 1000)
            {
                Log("[RX] Parser guard break");
                break;
            }
        }
    }
}

bool NetworkClient::TryExtractFrame(std::vector<uint8_t>& src, std::vector<uint8_t>& frame)
{
    frame.clear();

    if (src.empty()) return false;

    size_t at1 = FindByte(src, '@', 0);

    if (at1 == std::string::npos)
    {
        size_t crlf = FindCRLF(src, 0);
        if (crlf == std::string::npos) return false;

        frame.assign(src.begin(), src.begin() + crlf + 2);
        src.erase(src.begin(), src.begin() + crlf + 2);

        return true;
    }

    std::string cmd(src.begin(), src.begin() + at1);

    if (cmd == "A_D") return TryExtractAD(src, at1, frame);
    if (cmd == "A_R") return TryExtractAR(src, at1, frame);
    if (cmd == "A_O") return TryExtractAO(src, at1, frame);

    size_t crlf = FindCRLF(src, 0);
    if (crlf == std::string::npos) return false;

    frame.assign(src.begin(), src.begin() + crlf + 2);
    src.erase(src.begin(), src.begin() + crlf + 2);

    return true;
}

bool NetworkClient::TryExtractAD(std::vector<uint8_t>& src, size_t firstAt, std::vector<uint8_t>& frame)
{
    size_t secondAt = FindByte(src, '@', firstAt + 1);
    if (secondAt == std::string::npos) return false;

    std::string countStr(src.begin() + firstAt + 1, src.begin() + secondAt);

    int count = 0;

    try { count = std::stoi(countStr); }
    catch (...) { src.erase(src.begin()); return false; }

    if (count < 0)
    {
        src.erase(src.begin());
        return false;
    }

    size_t dataStart = secondAt + 1;
    size_t dataLength = static_cast<size_t>(count) * sizeof(double);
    size_t tailPos = dataStart + dataLength;

    if (src.size() < tailPos + 3) return false;

    if (!IsTail(src, tailPos))
    {
        src.erase(src.begin());
        return false;
    }

    frame.assign(src.begin(), src.begin() + tailPos + 3);
    src.erase(src.begin(), src.begin() + tailPos + 3);

    return true;
}

bool NetworkClient::TryExtractAR(std::vector<uint8_t>& src, size_t firstAt, std::vector<uint8_t>& frame)
{
    size_t secondAt = FindByte(src, '@', firstAt + 1);
    if (secondAt == std::string::npos) return false;

    std::string frameCountStr(src.begin() + firstAt + 1, src.begin() + secondAt);

    int frameCount = 0;

    try { frameCount = std::stoi(frameCountStr); }
    catch (...) { src.erase(src.begin()); return false; }

    if (frameCount <= 0)
    {
        src.erase(src.begin());
        return false;
    }

    size_t dataStart = secondAt + 1;

    size_t normalDataLength = AR_HEADER_SIZE + static_cast<size_t>(frameCount) * sizeof(double) * AR_NORMAL_COUNT;
    size_t pommDataLength = AR_HEADER_SIZE + static_cast<size_t>(frameCount) * sizeof(double) * AR_POMM_COUNT;

    size_t normalTail = dataStart + normalDataLength;
    size_t pommTail = dataStart + pommDataLength;

    if (src.size() >= normalTail + 3)
    {
        if (IsTail(src, normalTail))
        {
            frame.assign(src.begin(), src.begin() + normalTail + 3);
            src.erase(src.begin(), src.begin() + normalTail + 3);

            return true;
        }
    }

    if (src.size() >= pommTail + 3)
    {
        if (IsTail(src, pommTail))
        {
            frame.assign(src.begin(), src.begin() + pommTail + 3);
            src.erase(src.begin(), src.begin() + pommTail + 3);

            return true;
        }

        src.erase(src.begin());
        return false;
    }

    return false;
}

bool NetworkClient::TryExtractAO(std::vector<uint8_t>& src, size_t firstAt, std::vector<uint8_t>& frame)
{
    size_t dataStart = firstAt + 1;
    size_t tailPos = dataStart + AO_DATA_SIZE;

    if (src.size() < tailPos + 3) return false;

    if (!IsTail(src, tailPos))
    {
        src.erase(src.begin());
        return false;
    }

    frame.assign(src.begin(), src.begin() + tailPos + 3);
    src.erase(src.begin(), src.begin() + tailPos + 3);

    return true;
}

size_t NetworkClient::FindByte(const std::vector<uint8_t>& src, uint8_t value, size_t start)
{
    for (size_t i = start; i < src.size(); i++)
    {
        if (src[i] == value) return i;
    }

    return std::string::npos;
}

size_t NetworkClient::FindCRLF(const std::vector<uint8_t>& src, size_t start)
{
    for (size_t i = start; i + 1 < src.size(); i++)
    {
        if (src[i] == 0x0D && src[i + 1] == 0x0A) return i;
    }

    return std::string::npos;
}

bool NetworkClient::IsTail(const std::vector<uint8_t>& src, size_t pos)
{
    if (src.size() < pos + 3) return false;

    return src[pos] == '@' && src[pos + 1] == 0x0D && src[pos + 2] == 0x0A;
}

void NetworkClient::Log(const std::string& message)
{
    if (_logCallback) _logCallback(message);
}