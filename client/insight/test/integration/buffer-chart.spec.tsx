import { subDays } from "date-fns";
import { expect, test } from "vitest";
import { userEvent } from "vitest/browser";
import { BufferOccupancyChart } from "../../src/components/analysis/BufferChart.js";
import { LogMaterial, LogType } from "../../src/network/api.js";
import { renderInsightPage } from "./framework.js";

test("the buffer path updates when the moving average window changes", async () => {
  const chart = await renderInsightPage(<BufferOccupancyChart />, {
    last30Log: [
      {
        counter: 1,
        material: [
          new LogMaterial({ id: 1, uniq: "job", part: "part", proc: 1, numproc: 1, face: 1 }),
        ],
        type: LogType.PalletInStocker,
        startofcycle: false,
        endUTC: subDays(new Date(), 7),
        loc: "Stocker",
        locnum: 1,
        pal: 1,
        program: "",
        result: "WaitForMachine",
        elapsed: "PT8H",
        active: "PT0S",
      },
    ],
  });

  const pathData = () =>
    chart.container.querySelector('svg path[stroke-linecap="round"]')?.getAttribute("d") ?? "";
  await expect.poll(() => pathData().startsWith("M")).toBe(true);
  const originalPath = pathData();

  const slider = chart.getByRole("slider");
  await userEvent.tab();
  await expect.element(slider).toHaveFocus();
  await userEvent.keyboard("{ArrowRight}");
  await expect.element(slider).toHaveValue("13");
  await expect.poll(() => pathData() !== originalPath).toBe(true);

  await userEvent.keyboard("{ArrowLeft}");
  await expect.element(slider).toHaveValue("12");
  await expect.poll(() => pathData() === originalPath).toBe(true);
});
