#include "../native/GuardFrame.h"
#include "../native/GuardFrame.cpp"
#include <array>
#include <iostream>
#include <stdexcept>
#include <vector>

namespace {
void set16(std::vector<unsigned char>& b, size_t p, unsigned v) { b[p]=static_cast<unsigned char>(v); b[p+1]=static_cast<unsigned char>(v>>8); }
void set32(std::vector<unsigned char>& b, size_t p, unsigned v) { set16(b,p,v); set16(b,p+2,v>>16); }
void check(bool value) { if (!value) throw std::runtime_error("guard frame fixture failed"); }
std::vector<unsigned char> frame(const std::wstring& root) {
    std::vector<unsigned char> b(72 + 2 * root.size());
    b[0]=0x50; b[1]=0x47; b[2]=0x53; b[3]=0x42;
    set16(b,4,1); set16(b,6,1); set32(b,8,static_cast<unsigned>(b.size()));
    set32(b,12,12); set32(b,16,100); set32(b,24,13); set32(b,28,101);
    b[36]=1; set16(b,68,static_cast<unsigned>(root.size()));
    for (size_t i=0;i<root.size();++i) set16(b,72+2*i,root[i]);
    return b;
}
void rejected(const std::vector<unsigned char>& b, unsigned role=1) {
    bool threw=false;
    try { (void)ParseGuardFrame(b.data(),b.size(),static_cast<std::uint16_t>(role)); }
    catch (const std::exception&) { threw=true; }
    check(threw);
}
}
int wmain() {
    try {
        auto good=frame(L"C:\\CortexKit");
        auto parsed=ParseGuardFrame(good.data(),good.size(),1);
        check(parsed.innerPid==12 && parsed.managedPid==13 && parsed.kitRoot==L"C:\\CortexKit");
        auto b=good; b[3]=0; rejected(b);
        b=good; set16(b,4,2); rejected(b);
        rejected(good,2);
        b=good; set32(b,8,static_cast<unsigned>(b.size()-1)); rejected(b);
        b=good; set16(b,70,1); rejected(b);
        b=good; set32(b,12,0); rejected(b);
        b=good; set32(b,16,0); rejected(b);
        b=good; b[36]=0; rejected(b);
        b=good; set16(b,72,0xd800); rejected(b);
        b=good; set16(b,72,0); rejected(b);
        b=good; b.push_back(0); rejected(b);
        rejected(frame(L"C:\\folder\\..\\outside"));
        rejected(frame(L"C:\\folder\\file:stream"));
        rejected(frame(L"C:\\folder\\NUL.txt"));
        auto ready=EncodeGuardReadiness(2,12,100);
        check(ready[0]==0x50 && ready[1]==0x47 && ready[2]==0x53 && ready[3]==0x52 &&
            ready[4]==1 && ready[5]==0 && ready[6]==2 && ready[7]==0 && ready[8]==12 && ready[12]==100);
        std::vector<unsigned char> custody(32);
        custody[0]=0x50; custody[1]=0x47; custody[2]=0x53; custody[3]=0x48;
        set16(custody,4,1); set32(custody,8,2); set32(custody,12,32);
        set32(custody,16,123); set32(custody,24,456);
        auto handles=ParseGuardCustody(custody.data(),custody.size());
        check(handles.size()==2 && handles[0]==123 && handles[1]==456);
        auto rejectCustody = [](const std::vector<unsigned char>& value) {
            bool threw=false;
            try { (void)ParseGuardCustody(value.data(),value.size()); } catch (const std::exception&) { threw=true; }
            check(threw);
        };
        auto bad=custody; set32(bad,24,123); rejectCustody(bad);
        bad=custody; set16(bad,6,1); rejectCustody(bad);
        bad=custody; set32(bad,8,0); rejectCustody(bad);
        bad=custody; set32(bad,12,31); rejectCustody(bad);
        bad=custody; set32(bad,20,1); rejectCustody(bad); // x86 handle must fit uintptr_t
        std::cout << "PASS bounded PGSR, PGSB and PGSH frame fixtures\n";
        return 0;
    } catch (const std::exception& e) { std::cerr << e.what() << '\n'; return 1; }
}
