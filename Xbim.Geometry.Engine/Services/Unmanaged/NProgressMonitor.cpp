#include "NProgressMonitor.h"

NProgressMonitor::NProgressMonitor(Standard_Real maxDurationSeconds) :
	maxRunDuration(maxDurationSeconds)
{
	aTimer.Start();
}

Standard_Boolean NProgressMonitor::UserBreak()
{
	if (!timedOut && maxRunDuration > 0 && ElapsedTime() > maxRunDuration)
		timedOut = true;
	return timedOut;
}
