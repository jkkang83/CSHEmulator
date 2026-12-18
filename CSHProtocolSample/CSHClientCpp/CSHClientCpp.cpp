#include "NetworkClient.h"

#include <algorithm>
#include <chrono>
#include <condition_variable>
#include <cstring>
#include <ctime>
#include <iomanip>
#include <iostream>
#include <cmath>
#include <locale>
#include <map>
#include <mutex>
#include <sstream>
#include <thread>
#include <vector>

const bool OIS_OPTION = true;

// ============================================================
// Binary Reader
// ============================================================

int32_t ReadInt32LE(const std::vector<uint8_t>& buf, size_t& offset)
{
    int32_t value = 0;
    std::memcpy(&value, buf.data() + offset, sizeof(value));
    offset += sizeof(value);

    return value;
}

int64_t ReadInt64LE(const std::vector<uint8_t>& buf, size_t& offset)
{
    int64_t value = 0;
    std::memcpy(&value, buf.data() + offset, sizeof(value));
    offset += sizeof(value);

    return value;
}

double ReadDoubleLE(const std::vector<uint8_t>& buf, size_t& offset)
{
    double value = 0.0;
    std::memcpy(&value, buf.data() + offset, sizeof(value));
    offset += sizeof(value);

    return value;
}

std::vector<double> ReadArray(const std::vector<uint8_t>& buf, size_t& offset, int count)
{
    std::vector<double> result(count);

    for (int i = 0; i < count; i++) result[i] = ReadDoubleLE(buf, offset);

    return result;
}

// ============================================================
// Time
// ============================================================

std::string UnixTimeToString(int64_t unixTime)
{
    std::time_t t = static_cast<std::time_t>(unixTime);
    std::tm tmLocal{};

    localtime_s(&tmLocal, &t);

    std::ostringstream ss;
    ss << std::put_time(&tmLocal, "%Y-%m-%d %H:%M:%S");

    return ss.str();
}

// ============================================================
// A_D Parser
// ============================================================

void ParseAD(const std::vector<uint8_t>& frame, size_t firstAt)
{
    auto secondIt = std::find(frame.begin() + firstAt + 1, frame.end(), static_cast<uint8_t>('@'));
    if (secondIt == frame.end()) return;

    size_t secondAt = static_cast<size_t>(std::distance(frame.begin(), secondIt));
    std::string countStr(frame.begin() + firstAt + 1, frame.begin() + secondAt);

    int count = 0;

    try { count = std::stoi(countStr); }
    catch (...) { std::cout << "[WARN] A_D count parse fail" << std::endl; return; }

    size_t tailIdx = frame.size() - 3;
    size_t dataStart = secondAt + 1;
    size_t payloadLen = tailIdx - dataStart;

    if (payloadLen % sizeof(double) != 0)
    {
        std::cout << "[WARN] A_D payload size(" << payloadLen << ") not multiple of 8" << std::endl;
        return;
    }

    int actual = static_cast<int>(payloadLen / sizeof(double));

    if (actual != count) std::cout << "[WARN] A_D count mismatch header(" << count << ") != actual(" << actual << ")" << std::endl;

    std::vector<double> values(actual);
    size_t offset = dataStart;

    for (int i = 0; i < actual; i++)
    {
        std::memcpy(&values[i], frame.data() + offset, sizeof(double));
        offset += sizeof(double);
    }

    std::cout << "A_D Receive (count=" << count << ", doubles=" << actual << ")" << std::endl;
    std::cout << std::fixed << std::setprecision(3);

    if (actual == 6)
    {
        std::cout << "  X=" << values[0] << ", Y=" << values[1] << ", Z=" << values[2]
            << ", TX=" << values[3] << ", TY=" << values[4] << ", TZ=" << values[5] << std::endl;
    }
    else
    {
        for (int i = 0; i < actual; i++) std::cout << "  [" << i << "] " << values[i] << std::endl;
    }
}

// ============================================================
// A_R Parser
// ============================================================

void ParseAR(const std::vector<uint8_t>& frame, size_t firstAt)
{
    auto secondIt = std::find(frame.begin() + firstAt + 1, frame.end(), static_cast<uint8_t>('@'));
    if (secondIt == frame.end()) return;

    size_t secondAt = static_cast<size_t>(std::distance(frame.begin(), secondIt));
    std::string frameCountStr(frame.begin() + firstAt + 1, frame.begin() + secondAt);

    int frmCnt = 0;

    try { frmCnt = std::stoi(frameCountStr); }
    catch (...) { std::cout << "[WARN] A_R frameCount parse fail" << std::endl; return; }

    if (frmCnt <= 0) return;

    size_t tailIdx = frame.size() - 3;
    size_t dataStart = secondAt + 1;
    size_t payloadLen = tailIdx - dataStart;

    const size_t HEADER_SIZE = 44;

    if (payloadLen < HEADER_SIZE)
    {
        std::cout << "[WARN] A_R payload too small (" << payloadLen << ")" << std::endl;
        return;
    }

    std::vector<uint8_t> p(frame.begin() + dataStart, frame.begin() + tailIdx);
    size_t offset = 0;

    int64_t sTime = ReadInt64LE(p, offset);
    int32_t frameCt = ReadInt32LE(p, offset);
    double fps = ReadDoubleLE(p, offset);
    double ledL = ReadDoubleLE(p, offset);
    double ledR = ReadDoubleLE(p, offset);
    double testTime = ReadDoubleLE(p, offset);

    if (frameCt != frmCnt) std::cout << "[WARN] A_R frameCount mismatch header(" << frmCnt << ") != payload(" << frameCt << ")" << std::endl;

    size_t arrayDataBytes = payloadLen - HEADER_SIZE;
    size_t oneArrayBytes = static_cast<size_t>(frmCnt) * sizeof(double);

    if (oneArrayBytes == 0 || arrayDataBytes % oneArrayBytes != 0)
    {
        std::cout << "[WARN] A_R payload size invalid. Payload=" << payloadLen << ", Frame=" << frmCnt << std::endl;
        return;
    }

    int arrayCount = static_cast<int>(arrayDataBytes / oneArrayBytes);

    if (arrayCount != 9 && arrayCount != 17)
    {
        std::cout << "[WARN] A_R unknown data count = " << arrayCount << std::endl;
        return;
    }

    bool pseudoOMM = (arrayCount == 17);

    std::vector<double> X = ReadArray(p, offset, frmCnt);
    std::vector<double> Y = ReadArray(p, offset, frmCnt);
    std::vector<double> Z = ReadArray(p, offset, frmCnt);

    std::vector<double> TX, TY, TZ;
    std::vector<double> CoX, CoY, CoZ;

    if (OIS_OPTION)
    {
        CoX = ReadArray(p, offset, frmCnt);
        CoY = ReadArray(p, offset, frmCnt);
        CoZ = ReadArray(p, offset, frmCnt);

        TX = ReadArray(p, offset, frmCnt);
        TY = ReadArray(p, offset, frmCnt);
        TZ = ReadArray(p, offset, frmCnt);
    }
    else
    {
        TX = ReadArray(p, offset, frmCnt);
        TY = ReadArray(p, offset, frmCnt);
        TZ = ReadArray(p, offset, frmCnt);

        CoX = ReadArray(p, offset, frmCnt);
        CoY = ReadArray(p, offset, frmCnt);
        CoZ = ReadArray(p, offset, frmCnt);
    }

    std::vector<double> OmmX, OmmY, OmmZ, OmmTZ;
    std::vector<double> OmmrX, OmmrY, OmmrZ, OmmrTZ;

    if (pseudoOMM)
    {
        OmmX = ReadArray(p, offset, frmCnt);
        OmmY = ReadArray(p, offset, frmCnt);
        OmmZ = ReadArray(p, offset, frmCnt);
        OmmTZ = ReadArray(p, offset, frmCnt);

        OmmrX = ReadArray(p, offset, frmCnt);
        OmmrY = ReadArray(p, offset, frmCnt);
        OmmrZ = ReadArray(p, offset, frmCnt);
        OmmrTZ = ReadArray(p, offset, frmCnt);
    }

    if (offset != payloadLen) std::cout << "[WARN] A_R payload parsing mismatch. Read=" << offset << ", Total=" << payloadLen << std::endl;

    std::cout << std::fixed;
    std::cout << "A_R Receive" << std::endl;
    std::cout << "  Frame     = " << frmCnt << std::endl;
    std::cout << "  FPS       = " << std::setprecision(2) << fps << std::endl;
    std::cout << "  LED Left  = " << std::setprecision(2) << ledL << std::endl;
    std::cout << "  LED Right = " << std::setprecision(2) << ledR << std::endl;
    std::cout << "  Test Time = " << std::setprecision(3) << testTime << std::endl;
    std::cout << "  Data Cnt  = " << arrayCount << std::endl;
    std::cout << "  PseudoOMM = " << (pseudoOMM ? "True" : "False") << std::endl;
    std::cout << "  Trigger   = " << UnixTimeToString(sTime) << std::endl;

    std::cout << std::setprecision(2);

    for (int i = 0; i < frmCnt; i++)
    {
        if (pseudoOMM)
        {
            std::cout << "[" << i << "] "
                << "X=" << X[i] << ", "
                << "Y=" << Y[i] << ", "
                << "Z=" << Z[i] << ", "
                << "TX=" << TX[i] << ", "
                << "TY=" << TY[i] << ", "
                << "TZ=" << TZ[i] << ", "
                << "CoX=" << CoX[i] << ", "
                << "CoY=" << CoY[i] << ", "
                << "CoZ=" << CoZ[i] << ", "
                << "OmmX=" << OmmX[i] << ", "
                << "OmmY=" << OmmY[i] << ", "
                << "OmmZ=" << OmmZ[i] << ", "
                << "OmmTZ=" << OmmTZ[i] << ", "
                << "OmmrX=" << OmmrX[i] << ", "
                << "OmmrY=" << OmmrY[i] << ", "
                << "OmmrZ=" << OmmrZ[i] << ", "
                << "OmmrTZ=" << OmmrTZ[i] << std::endl;
        }
        else
        {
            std::cout << "[" << i << "] "
                << "X=" << X[i] << ", "
                << "Y=" << Y[i] << ", "
                << "Z=" << Z[i] << ", "
                << "TX=" << TX[i] << ", "
                << "TY=" << TY[i] << ", "
                << "TZ=" << TZ[i] << ", "
                << "CoX=" << CoX[i] << ", "
                << "CoY=" << CoY[i] << ", "
                << "CoZ=" << CoZ[i] << std::endl;
        }
    }
}

// ============================================================
// A_O Parser
// ASCII Name=Value pairs; SW_Version remains a string
// ============================================================

const char* const SettingOptionKeys[] = {
    "SW_Version", "Raw_Gain", "Gamma", "Exposure", "LED_Left", "LED_Right",
    "MasterTilt_Rot_X", "MasterTilt_Rot_Y", "MasterTilt_Rot_Z", "MasterTilt_Rot_TX", "MasterTilt_Rot_TY", "MasterTilt_Rot_TZ",
    "OIS_Option", "Pseudo_OMM", "Master_Set_Tilt",
    "Prism_Coordinate_System", "Reverse_Camera", "Euler_Rotation", "Fiducial_Score"
};

bool IsSettingOptionFlag(const std::string& key)
{
    return key == "OIS_Option" || key == "Pseudo_OMM" || key == "Master_Set_Tilt" || key == "Prism_Coordinate_System" || key == "Reverse_Camera" || key == "Euler_Rotation";
}

bool TryParseSettingOptions(const std::string& payload, std::map<std::string, std::string>& options, std::string& error)
{
    options.clear();
    error.clear();
    auto trim = [](const std::string& value)
        {
            size_t first = value.find_first_not_of(' ');
            if (first == std::string::npos) return std::string();
            return value.substr(first, value.find_last_not_of(' ') - first + 1);
        };
    if (payload.empty()) { error = "payload empty"; return false; }
    for (unsigned char c : payload)
    {
        if (c >= 0x20 && c <= 0x7E && c != '@') continue;
        error = "invalid ASCII payload"; return false;
    }

    size_t start = 0;
    while (start <= payload.size())
    {
        size_t comma = payload.find(',', start);
        std::string item = payload.substr(start, comma == std::string::npos ? comma : comma - start);
        size_t equal = item.find('=');
        if (equal == std::string::npos || equal == 0 || equal + 1 == item.size() || item.find('=', equal + 1) != std::string::npos)
        {
            error = "invalid Name=Value pair"; return false;
        }
        std::string key = trim(item.substr(0, equal));
        std::string value = trim(item.substr(equal + 1));
        if (key.empty() || value.empty() || !options.emplace(key, value).second) { error = "empty or duplicate field: " + key; return false; }
        if (comma == std::string::npos) break;
        start = comma + 1;
    }

    for (size_t i = 0; i < sizeof(SettingOptionKeys) / sizeof(SettingOptionKeys[0]); i++)
    {
        std::string key = SettingOptionKeys[i];
        auto item = options.find(key);
        if (item == options.end()) { error = "missing field: " + key; return false; }
        if (i == 0) continue; // SW_Version is a string, including its CSH prefix.
        const std::string& value = item->second;
        if (IsSettingOptionFlag(key))
        {
            if (value == "0" || value == "1") continue;
            error = "invalid flag: " + key; return false;
        }
        double number;
        std::istringstream input(value);
        input.imbue(std::locale::classic());
        if ((input >> std::noskipws >> number) && input.eof() && std::isfinite(number)) continue;
        error = "invalid number: " + key; return false;
    }
    return true;
}

void ParseAO(const std::vector<uint8_t>& frame, size_t firstAt)
{
    if (firstAt >= frame.size() || frame.size() - firstAt < 5)
    {
        std::cout << "[WARN] A_O packet too small" << std::endl;
        return;
    }
    size_t tailIdx = frame.size() - 3;
    if (frame[tailIdx] != '@' || frame[tailIdx + 1] != 0x0D || frame[tailIdx + 2] != 0x0A)
    {
        std::cout << "[WARN] A_O tail invalid" << std::endl;
        return;
    }

    std::string payload(frame.begin() + firstAt + 1, frame.begin() + tailIdx);
    std::map<std::string, std::string> options;
    std::string error;
    if (!TryParseSettingOptions(payload, options, error))
    {
        std::cout << "[WARN] A_O " << error << std::endl;
        return;
    }

    std::cout << "A_O Receive - Setting Option (ASCII)" << std::endl;
    for (const char* key : SettingOptionKeys) std::cout << "  " << key << " = " << options.at(key) << std::endl;
}

// ============================================================
// Frame
// ============================================================

void ProcessFrame(const std::vector<uint8_t>& frame)
{
    auto firstIt = std::find(frame.begin(), frame.end(), static_cast<uint8_t>('@'));

    if (firstIt == frame.end())
    {
        std::string line(frame.begin(), frame.end());

        while (!line.empty() && (line.back() == '\r' || line.back() == '\n')) line.pop_back();

        std::cout << "RX: " << line << std::endl;

        return;
    }

    size_t firstAt = static_cast<size_t>(std::distance(frame.begin(), firstIt));
    std::string cmd(frame.begin(), frame.begin() + firstAt);

    if (cmd == "A_S") { std::cout << "A_S Receive - Start Ready" << std::endl; return; }

    if (cmd == "A_D")
    {
        ParseAD(frame, firstAt);
        return;
    }

    if (cmd == "A_R")
    {
        ParseAR(frame, firstAt);
        return;
    }

    if (cmd == "A_O")
    {
        ParseAO(frame, firstAt);
        return;
    }

    if (cmd == "A_M")
    {
        auto secondIt = std::find(frame.begin() + firstAt + 1, frame.end(), static_cast<uint8_t>('@'));

        if (secondIt != frame.end())
        {
            size_t secondAt = static_cast<size_t>(std::distance(frame.begin(), secondIt));
            std::string markId(frame.begin() + firstAt + 1, frame.begin() + secondAt);

            std::cout << "A_M Receive (Mark ID = " << markId << ")" << std::endl;
        }

        return;
    }

    if (cmd == "A_V")
    {
        std::cout << "A_V Receive - Image Save Complete" << std::endl;
        return;
    }

    std::string line(frame.begin(), frame.end());

    while (!line.empty() && (line.back() == '\r' || line.back() == '\n')) line.pop_back();

    std::cout << "RX: " << line << std::endl;
}

// ============================================================
// Test Commands
// ============================================================

void TestNormalMode(NetworkClient& client, int frameCount)
{
    std::cout << std::endl;
    std::cout << "===== Normal Mode Test =====" << std::endl;

    client.SendCommand("P_S", { "9" });

    std::this_thread::sleep_for(std::chrono::milliseconds(100));

    client.SendCommand("R_S", { std::to_string(frameCount) });
}

void TestPseudoOMMMode(NetworkClient& client, int frameCount)
{
    std::cout << std::endl;
    std::cout << "===== Pseudo OMM Mode Test =====" << std::endl;

    client.SendCommand("P_S", { "17" });

    std::this_thread::sleep_for(std::chrono::milliseconds(100));

    client.SendCommand("R_S", { std::to_string(frameCount) });
}

void TestVisionSave(NetworkClient& client)
{
    int startIndex = 3;
    int endIndex = 50;
    std::string barcode = "ABCD1234";
    std::string sweepName = "CL_LAMP";

    std::cout << std::endl;
    std::cout << "===== Vision Image Save Test =====" << std::endl;
    std::cout << "R_V Send, Start:" << startIndex << ", End:" << endIndex << ", Barcode:" << barcode << ", Sweep:" << sweepName << std::endl;

    client.SendCommand("R_V", {
            std::to_string(startIndex),
            std::to_string(endIndex),
            barcode,
            sweepName
        });
}

void TestSettingOption(NetworkClient& client)
{
    std::cout << std::endl;
    std::cout << "===== Setting Option Test =====" << std::endl;
    std::cout << "R_O Send" << std::endl;

    client.SendCommand("R_O");
}

// ============================================================
// Main
// ============================================================

int main()
{
    NetworkClient client;

    std::mutex frameMutex;
    std::condition_variable frameCv;
    bool frameReady = false;

    client.SetLogCallback([](const std::string& msg) {
        std::cout << msg << std::endl;
        });

    client.SetFrameCallback([&](const std::vector<uint8_t>& frame) {
        ProcessFrame(frame);

        {
            std::lock_guard<std::mutex> lock(frameMutex);
            frameReady = true;
        }

        frameCv.notify_one();
        });

    if (!client.Start("127.0.0.1", 5000))
    {
        std::cout << "Client Start Fail" << std::endl;
        return 0;
    }

    std::cout << "Waiting Server..." << std::endl;

    while (!client.IsConnected()) std::this_thread::sleep_for(std::chrono::milliseconds(100));

    while (true)
    {
        std::cout << std::endl;
        std::cout << "====================================" << std::endl;
        std::cout << " CSH TCP/IP Client Sample" << std::endl;
        std::cout << "====================================" << std::endl;
        std::cout << " 1. Normal Mode       (9 Data)" << std::endl;
        std::cout << " 2. Pseudo OMM Mode  (17 Data)" << std::endl;
        std::cout << " 3. Vision Image Save   (R_V)" << std::endl;
        std::cout << " 4. Setting Option      (R_O)" << std::endl;
        std::cout << " 0. Exit" << std::endl;
        std::cout << "====================================" << std::endl;
        std::cout << "Select : ";

        int menu = 0;
        std::cin >> menu;

        if (menu == 0) break;

        int frameCount = 10;

        if (menu == 1 || menu == 2)
        {
            std::cout << "Frame Count : ";
            std::cin >> frameCount;

            if (frameCount <= 0)
            {
                std::cout << "Invalid Frame Count" << std::endl;
                continue;
            }
        }

        {
            std::lock_guard<std::mutex> lock(frameMutex);
            frameReady = false;
        }

        switch (menu)
        {
        case 1:
            TestNormalMode(client, frameCount);
            break;

        case 2:
            TestPseudoOMMMode(client, frameCount);
            break;

        case 3:
            TestVisionSave(client);
            break;

        case 4:
            TestSettingOption(client);
            break;

        default:
            std::cout << "Invalid Menu" << std::endl;
            break;
        }

        if (menu >= 1 && menu <= 4)
        {
            std::unique_lock<std::mutex> lock(frameMutex);
            frameCv.wait(lock, [&] { return frameReady; });
        }
    }

    client.Stop();

    return 0;
}