#include "stm32g431xx.h"

static void send_byte(uint8_t byte)
{
    while (!(USART1->ISR & USART_ISR_TXE_TXFNF)) {}
    USART1->TDR = byte;
}

static void send_text(const char *text)
{
    while (*text) send_byte((uint8_t)*text++);
}

__attribute__((noreturn, used, section(".text.entry")))
void probe_entry(void)
{
    __disable_irq();

    /* Use HSI16 directly for a known USART and SysTick clock. */
    RCC->CR |= RCC_CR_HSION;
    while (!(RCC->CR & RCC_CR_HSIRDY)) {}
    RCC->CFGR = (RCC->CFGR & ~RCC_CFGR_SW_Msk) | RCC_CFGR_SW_HSI;
    while ((RCC->CFGR & RCC_CFGR_SWS_Msk) != RCC_CFGR_SWS_HSI) {}
    RCC->CFGR &= ~(RCC_CFGR_HPRE_Msk | RCC_CFGR_PPRE2_Msk);
    RCC->CCIPR &= ~RCC_CCIPR_USART1SEL_Msk;
    RCC->AHB2ENR |= RCC_AHB2ENR_GPIOAEN;
    RCC->APB2ENR |= RCC_APB2ENR_USART1EN;
    (void)RCC->APB2ENR;

    GPIOA->AFR[1] = (GPIOA->AFR[1] & ~(0xffu << 4)) | (0x77u << 4);
    GPIOA->MODER = (GPIOA->MODER & ~(0xfu << 18)) | (0xau << 18);
    USART1->CR1 = 0;
    USART1->CR2 = 0;
    USART1->CR3 = 0;
    USART1->PRESC = 0;
    USART1->BRR = (16000000u + 57600u) / 115200u;
    USART1->CR1 = USART_CR1_UE | USART_CR1_TE | USART_CR1_RE;

    SysTick->LOAD = 160000u - 1u;
    SysTick->VAL = 0;
    SysTick->CTRL = SysTick_CTRL_CLKSOURCE_Msk | SysTick_CTRL_ENABLE_Msk;

    send_text("STM32G431 UART probe ready\r\n");
    unsigned ticks = 0, sample = 0;
    for (;;) {
        if (USART1->ISR & USART_ISR_RXNE_RXFNE) send_byte((uint8_t)USART1->RDR);
        USART1->ICR = USART_ICR_ORECF | USART_ICR_FECF | USART_ICR_NECF;
        if ((SysTick->CTRL & SysTick_CTRL_COUNTFLAG_Msk) && ++ticks == 50) {
            ticks = 0;
            send_text("d:");
            send_byte((uint8_t)('0' + sample));
            send_byte(',');
            send_byte((uint8_t)('9' - sample));
            send_text("\r\n");
            sample = (sample + 1u) % 10u;
        }
    }
}
