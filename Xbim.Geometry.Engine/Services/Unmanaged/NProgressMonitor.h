#pragma once
#include <OSD_Timer.hxx>
#include <Message_ProgressIndicator.hxx>
#include <Message_ProgressScope.hxx>

//Cancels an OCCT algorithm that runs longer than the given number of seconds; zero or less means no limit.
//OCCT asks the indicator, not the range, whether to stop, so pass Start() to the algorithm and hold the monitor in a Handle.
//The algorithm only stops where it asks, so it may run for some time beyond the limit.
class NProgressMonitor : public Message_ProgressIndicator
{
private:
	OSD_Timer aTimer;
	Standard_Real maxRunDuration;
	bool timedOut = false;
public:
	NProgressMonitor(Standard_Real maxDurationSeconds);
	Standard_Boolean UserBreak() override;
	void Show(const Message_ProgressScope&, const Standard_Boolean) override {}
	Standard_Real ElapsedTime() { return aTimer.ElapsedTime(); }
	bool TimedOut() const { return timedOut; }
};
